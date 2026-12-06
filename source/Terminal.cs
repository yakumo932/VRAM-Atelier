using System;
using System.IO;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

// A pseudoconsole keeps console-based GPU selection and Ctrl+C available on Windows 11.
internal sealed class Terminal : IDisposable
{
    [StructLayout(LayoutKind.Sequential)] struct Size { public short X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct Startup {
        public int cb; public IntPtr reserved, desktop, title;
        public int x,y,w,h,cx,cy,fill,flags; public short show, count;
        public IntPtr bytes, input, output, error, attributes;
    }
    [StructLayout(LayoutKind.Sequential)] struct ProcessInfo { public IntPtr process, thread; public int pid, tid; }
    [DllImport("kernel32",SetLastError=true)] static extern bool CreatePipe(out SafeFileHandle read,out SafeFileHandle write,IntPtr sa,int size);
    [DllImport("kernel32")] static extern int CreatePseudoConsole(Size size,SafeFileHandle read,SafeFileHandle write,uint flags,out IntPtr pc);
    [DllImport("kernel32")] static extern void ClosePseudoConsole(IntPtr pc);
    [DllImport("kernel32",SetLastError=true)] static extern bool InitializeProcThreadAttributeList(IntPtr list,int count,int flags,ref IntPtr size);
    [DllImport("kernel32",SetLastError=true)] static extern bool UpdateProcThreadAttribute(IntPtr list,uint flags,IntPtr key,IntPtr value,IntPtr size,IntPtr prev,IntPtr returned);
    [DllImport("kernel32")] static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32",CharSet=CharSet.Unicode,SetLastError=true)] static extern bool CreateProcess(string app,StringBuilder cmd,IntPtr sa,IntPtr ta,bool inherit,uint flags,IntPtr env,string cwd,ref Startup startup,out ProcessInfo info);
    [DllImport("kernel32")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32")] static extern uint WaitForSingleObject(IntPtr h,uint ms);
    [DllImport("kernel32")] static extern bool TerminateProcess(IntPtr h,uint code);
    [DllImport("kernel32")] static extern bool GetExitCodeProcess(IntPtr h,out uint code);
    readonly object gate=new object();
    IntPtr pc,process;
    FileStream input,output;
    public Action<string> Received;
    public Action<uint> Ended;
    static void Check(bool ok) { if(!ok) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()); }
    public void Start(string path) {
        SafeFileHandle ir=null,iw=null,or=null,ow=null;
        IntPtr list=IntPtr.Zero; bool initialized=false;
        try {
            Check(CreatePipe(out ir,out iw,IntPtr.Zero,0)); Check(CreatePipe(out or,out ow,IntPtr.Zero,0));
            Marshal.ThrowExceptionForHR(CreatePseudoConsole(new Size { X=180,Y=45 },ir,ow,0,out pc));
            input=new FileStream(iw,FileAccess.Write); iw=null;
            output=new FileStream(or,FileAccess.Read); or=null;
            IntPtr bytes=IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero,1,0,ref bytes);
            list=Marshal.AllocHGlobal(bytes); Check(InitializeProcThreadAttributeList(list,1,0,ref bytes)); initialized=true;
            Check(UpdateProcThreadAttribute(list,0,(IntPtr)0x20016,pc,(IntPtr)IntPtr.Size,IntPtr.Zero,IntPtr.Zero));
            Startup st=new Startup { cb=Marshal.SizeOf(typeof(Startup)),attributes=list };
            ProcessInfo pi;
            Check(CreateProcess(path,new StringBuilder("\""+path+"\""),IntPtr.Zero,IntPtr.Zero,false,0x80000,IntPtr.Zero,Path.GetDirectoryName(path),ref st,out pi));
            process=pi.process; CloseHandle(pi.thread);
        } catch { Dispose(); if(output!=null) output.Dispose(); throw; }
        finally {
            if(initialized) DeleteProcThreadAttributeList(list);
            if(list!=IntPtr.Zero) Marshal.FreeHGlobal(list);
            foreach(var handle in new[]{ir,iw,or,ow}) if(handle!=null) handle.Dispose();
        }
        var reader=new Thread(ReadOutput){IsBackground=true}; reader.Start();
        new Thread(delegate() {
            WaitForSingleObject(process,0xffffffff);
            uint code; GetExitCodeProcess(process,out code);
            lock(gate) {
                if(pc!=IntPtr.Zero) { ClosePseudoConsole(pc); pc=IntPtr.Zero; }
                CloseHandle(process); process=IntPtr.Zero;
                if(input!=null) {input.Dispose(); input=null;}
            }
            reader.Join(); Ended(code);
        }) {IsBackground=true}.Start();
    }
    void ReadOutput() {
        try { using(var r=new StreamReader(output,Encoding.UTF8)) {var buf=new char[4096]; int n; while((n=r.Read(buf,0,buf.Length))>0) Received(new string(buf,0,n));} }
        catch(IOException) {}
    }
    public void Send(string value) {
        lock(gate) {if(input==null)return; var b=Encoding.UTF8.GetBytes(value); try{input.Write(b,0,b.Length);input.Flush();}catch(IOException){}}
    }
    public void Dispose() {
        lock(gate) {
            if(process!=IntPtr.Zero) {TerminateProcess(process,1);return;}
            if(pc!=IntPtr.Zero){ClosePseudoConsole(pc);pc=IntPtr.Zero;}
            if(input!=null){input.Dispose();input=null;}
        }
    }
}
