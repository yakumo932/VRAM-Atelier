using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

// The COM method slots below follow the Windows SDK's IDXGIFactory1,
// IDXGIAdapter1, ID3D11Device and ID3D11DeviceContext interfaces.
internal static class MemoryTest {
    const int BlockBytes=8*1024*1024, BlockCount=8;
    internal const int FootprintMiB=64;
    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)]
    struct AdapterDesc {
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=128)] public string Name;
        public uint Vendor,Device,Subsystem,Revision;
        public UIntPtr Dedicated, System, Shared;
        public long Luid; public uint Flags;
    }
    [StructLayout(LayoutKind.Sequential)] struct BufferDesc {public uint Size,Usage,Bind,Cpu,Misc,Stride;}
    [StructLayout(LayoutKind.Sequential)] struct Mapped {public IntPtr Data;public uint RowPitch,DepthPitch;}
    delegate int EnumAdapter(IntPtr factory,uint index,out IntPtr adapter);
    delegate int GetDesc(IntPtr adapter,out AdapterDesc desc);
    delegate int CreateBuffer(IntPtr device,ref BufferDesc desc,IntPtr initial,out IntPtr buffer);
    delegate void Update(IntPtr ctx,IntPtr dst,uint sub,IntPtr box,IntPtr src,uint row,uint depth);
    delegate void Copy(IntPtr ctx,IntPtr dst,IntPtr src);
    delegate int Map(IntPtr ctx,IntPtr res,uint sub,uint kind,uint flags,out Mapped mapped);
    delegate void Unmap(IntPtr ctx,IntPtr res,uint sub);
    [DllImport("dxgi.dll",ExactSpelling=true)] static extern int CreateDXGIFactory1(ref Guid iid,out IntPtr factory);
    [DllImport("d3d11.dll",ExactSpelling=true)] static extern int D3D11CreateDevice(IntPtr adapter,uint kind,IntPtr module,uint flags,IntPtr levels,uint count,uint sdk,out IntPtr device,out uint level,out IntPtr ctx);

    static T Slot<T>(IntPtr obj,int index) where T:class {
        return (T)(object)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj),index*IntPtr.Size),typeof(T));
    }
    static void Release(IntPtr p){if(p!=IntPtr.Zero)Marshal.Release(p);}
    static IntPtr SelectAdapter(out string name,out ulong capacity) {
        name=null; IntPtr factory=IntPtr.Zero,best=IntPtr.Zero; capacity=0;
        var iid=new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
        try {
            Marshal.ThrowExceptionForHR(CreateDXGIFactory1(ref iid,out factory));
            var next=Slot<EnumAdapter>(factory,12);
            for(uint i=0;;i++){
                IntPtr adapter;int hr=next(factory,i,out adapter);
                if(hr==unchecked((int)0x887A0002))break;
                Marshal.ThrowExceptionForHR(hr);
                try{
                    AdapterDesc d;Marshal.ThrowExceptionForHR(Slot<GetDesc>(adapter,10)(adapter,out d));
                    ulong bytes=d.Dedicated.ToUInt64();
                    if((d.Flags&2)==0 && bytes>=FootprintMiB*1024*1024UL && (best==IntPtr.Zero || bytes>capacity)){
                        Release(best);best=adapter;adapter=IntPtr.Zero; capacity=bytes;name=d.Name;
                    }
                }finally{Release(adapter);}
            }
            if(best==IntPtr.Zero)throw new InvalidOperationException("専用メモリ64 MiB以上のハードウェアGPUが見つかりません。");
            return best;
        }catch{Release(best);throw;}finally{Release(factory);}
    }
    [StructLayout(LayoutKind.Sequential)] struct BudgetInfo {public ulong Budget,Usage,AvailableReservation,Reservation;}
    delegate int QueryBudget(IntPtr adapter,uint node,uint segment,out BudgetInfo info);
    const ulong MiB=1024*1024;
    static BudgetInfo LocalBudget(IntPtr adapter3){
        BudgetInfo info;Marshal.ThrowExceptionForHR(Slot<QueryBudget>(adapter3,14)(adapter3,0,0,out info));return info;
    }
    static void CheckBudget(IntPtr adapter3,ulong initialTarget,ulong initialUsage){
        var now=LocalBudget(adapter3);
        if(now.Usage>now.Budget || now.Budget-now.Usage<32*MiB || now.Budget<initialUsage+initialTarget)
            throw new InvalidOperationException("実行中にGPU予算が減少しました。照合できた範囲は直前の進捗を確認してください。");
    }
    static uint Pattern(int pass,long word) {
        unchecked {
            switch(pass){
                case 0:return 0x55555555;
                case 1:return 0xAAAAAAAA;
                case 4:return 0;
                case 5:return uint.MaxValue;
                case 6:return 1u << (int)(word & 31);
                case 7:return ~(1u << (int)(word & 31));
                default:uint x=(uint)word*0x9E3779B1u;x^=(uint)(word>>32)*0x85EBCA6Bu;x^=x>>16;return pass==2?x:~x;
            }
        }
    }
    internal sealed class Mismatch : Exception {
        public readonly int Index;
        public readonly uint Expected, First;
        public Mismatch(int index,long start,int pass,uint expected,uint first)
            :base(string.Format("論理オフセット 0x{0:X8}  期待値 0x{1:X8}  初回 0x{2:X8}  相違ビットマスク 0x{3:X8}  パターン {4}",
                 (start+index)*4,expected,first,expected^first,pass+1)){
            Index=index;Expected=expected;First=first;
        }
        public string DescribeRetry(uint second){
            string result=second==Expected?"再読時は一致":second==First?"同じ不一致が再現":"異なる不一致を検出";
            return string.Format("再読 0x{0:X8}  相違ビットマスク 0x{1:X8}  {2}",second,Expected^second,result);
        }
    }
    internal static unsafe void Compare(IntPtr actual,int count,int pass,long start,CancellationToken token) {
        var words=(uint*)actual;
        for(int i=0;i<count;i++){
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            uint expected=Pattern(pass,start+i), found=words[i];
            if(expected!=found)throw new Mismatch(i,start,pass,expected,found);
        }
    }
    internal static unsafe int Run(CancellationToken token,Action<string> selected,Action<string> log,bool softwareTest=false,bool extended=false){
        IntPtr adapter=IntPtr.Zero,dev=IntPtr.Zero,ctx=IntPtr.Zero,stage=IntPtr.Zero;
        var blocks=new List<IntPtr>(); IntPtr adapter3=IntPtr.Zero;
        try {
            string name="WARP (software test)";
            ulong capacity=0; if(!softwareTest)adapter=SelectAdapter(out name,out capacity);
            selected(name);uint level;
            Marshal.ThrowExceptionForHR(D3D11CreateDevice(adapter,softwareTest?5u:0u,IntPtr.Zero,0,IntPtr.Zero,0,7,out dev,out level,out ctx));
            var create=Slot<CreateBuffer>(dev,3);
            var update=Slot<Update>(ctx,48);var copy=Slot<Copy>(ctx,47);
            var map=Slot<Map>(ctx,14);var unmap=Slot<Unmap>(ctx,15);
            var desc=new BufferDesc{Size=BlockBytes};
            int count=BlockCount;
            ulong initialUsage=0,target=0;
            if(extended){
                Guid iid=new Guid("645967A4-1392-4310-A798-8053CE3E93FD");
                Marshal.ThrowExceptionForHR(Marshal.QueryInterface(adapter,ref iid,out adapter3));
                var info=LocalBudget(adapter3);initialUsage=info.Usage;
                ulong limit=Math.Min(capacity,info.Budget);
                ulong reserve=Math.Max(256*MiB,limit/20);
                ulong free=limit>info.Usage?limit-info.Usage:0;
                target=free>reserve?((free-reserve)/BlockBytes)*BlockBytes:0;
                if(target<BlockBytes)throw new InvalidOperationException("利用可能な専用メモリ予算が不足しています。");
                count=checked((int)(target/BlockBytes));
                log(string.Format("DXGI専用メモリ {0:N0} MiB ／ Windows予算 {1:N0} MiB ／ 開始時使用 {2:N0} MiB ／ 検査予定 {3:N0} MiB",capacity/MiB,info.Budget/MiB,info.Usage/MiB,target/MiB));
            }
            for(int i=0;i<count;i++){
                if(extended && i%32==0)CheckBudget(adapter3,target,initialUsage);
                token.ThrowIfCancellationRequested();
                IntPtr p;Marshal.ThrowExceptionForHR(create(dev,ref desc,IntPtr.Zero,out p));blocks.Add(p);
            }
            desc.Usage=3;desc.Cpu=0x20000;
            Marshal.ThrowExceptionForHR(create(dev,ref desc,IntPtr.Zero,out stage));
            var data=new uint[BlockBytes/4];string[] labels={"0x55555555","0xAAAAAAAA","アドレス依存","アドレス依存・反転","全ビット 0","全ビット 1","ワードごとに1ビットを移動","ワードごとに1ビットを移動・反転"};
            int passes=extended?labels.Length:4;
            for(int pass=0;pass<passes;pass++){
                log(string.Format("{0}/{1}　{2}　書き込み開始",pass+1,passes,labels[pass]));
                for(int b=0;b<blocks.Count;b++){
                    token.ThrowIfCancellationRequested();
                    if(extended && b%32==0)CheckBudget(adapter3,target,initialUsage);
                    long start=(long)b*data.Length;
                    for(int i=0;i<data.Length;i++)data[i]=Pattern(pass,start+i);
                    fixed(uint* ptr=data)update(ctx,blocks[b],0,IntPtr.Zero,(IntPtr)ptr,0,0);
                }
                for(int b=0;b<blocks.Count;b++){
                    if(extended && b%32==0)CheckBudget(adapter3,target,initialUsage);
                    token.ThrowIfCancellationRequested();copy(ctx,stage,blocks[b]);Mapped m;
                    Marshal.ThrowExceptionForHR(map(ctx,stage,0,1,0,out m));
                    try{
                        try{Compare(m.Data,data.Length,pass,(long)b*data.Length,token);}
                        finally{unmap(ctx,stage,0);}
                    }catch(Mismatch error){
                        // Unmap first, then issue a fresh GPU copy of the same, unmodified buffer.
                        log(error.Message);
                        try{
                            copy(ctx,stage,blocks[b]);
                            Marshal.ThrowExceptionForHR(map(ctx,stage,0,1,0,out m));
                            try{log(error.DescribeRetry(((uint*)m.Data)[error.Index]));}
                            finally{unmap(ctx,stage,0);}
                        }catch(COMException ex){log(string.Format("再読未完了  0x{0:X8}",ex.HResult));}
                        throw;
                    }
                    if(extended && (b+1)%128==0)log(string.Format("{0}/{1}　照合済み {2:N0} / {3:N0} MiB",pass+1,passes,(b+1)*8,count*8));
                }
                log(string.Format("{0}/{1}　{2} MiB 照合完了",pass+1,passes,count*8));
            }
            return count*8;
        }finally{Release(adapter3);Release(stage);foreach(var b in blocks)Release(b);Release(ctx);Release(dev);Release(adapter);}
    }
}
