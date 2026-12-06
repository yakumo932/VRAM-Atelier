using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Reflection;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Threading;
using Microsoft.Win32;

internal static class Reports {
    public static string[] FaultChannels(string source) {
        var channels=new List<string>();
        foreach(Match row in Regex.Matches(source,@"(?im)^[ \t]*\|?[ \t]*(FBIO[ \t]*[A-Z]\d+)[ \t]+(\d+)[ \t]+(\d+)[ \t]+(\d+)\b"))
            if(row.Groups.Cast<Group>().Skip(2).Any(g=>g.Value.Trim('0').Length>0)) channels.Add(row.Groups[1].Value.ToUpperInvariant());
        return channels.Select(c=>Regex.Replace(c,@"\s+","")).Distinct().ToArray();
    }
    public static string Analyze(string source){
        var channels=FaultChannels(source);
        if(channels.Length>0) return "エラー検出  ·  "+string.Join(", ",channels.Distinct());
        if(Regex.IsMatch(source,@"(?im)^\s*(?:Result\s*[:=]\s*)?FAIL(?:ED)?\s*$|^\s*(?:Read|Write|Unknown) Error Count\s*:\s*0*[1-9]\d*\b")) return "エラー検出";
        if(Regex.IsMatch(source,@"(?im)^\s*(?:Result\s*[:=]\s*)?PASS(?:ED)?\s*$")) return "ログ判定  ·  PASS";
        return "判定情報を特定できません";
    }
}
internal sealed class Atelier {
    Window ui; TextBlock state,device,clock,title; TextBox log,index; Button run,stop,import,settings;
    CancellationTokenSource builtin;
    string[] faultChannels=new string[0];
    Terminal session;
    readonly StringBuilder pending=new StringBuilder();
    string carry="", tail="",toolPath="";
    bool error,standard,fault,stopping,interruptSent,answered;
    readonly Stopwatch elapsed=new Stopwatch(); TimeSpan interruptAt;
    readonly DispatcherTimer tick=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(160)};
    readonly string config=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"VRAMAtelier","engine.txt");
    T Get<T>(string key) where T:class {return (T)ui.FindName(key);}
    [STAThread] public static void Main() {new Atelier().Show();}
    void Show() {
        using(var s=Assembly.GetExecutingAssembly().GetManifestResourceStream("Window.xaml")) ui=(Window)XamlReader.Load(s);
        state=Get<TextBlock>("State");device=Get<TextBlock>("Device");clock=Get<TextBlock>("Clock");title=Get<TextBlock>("LogTitle");
        log=Get<TextBox>("Log");index=Get<TextBox>("Index");run=Get<Button>("Run");stop=Get<Button>("Stop");import=Get<Button>("Import");settings=Get<Button>("Settings");
        try{if(File.Exists(config))toolPath=File.ReadAllText(config);}catch(IOException){}
        Get<Button>("Board").Click+=(s,e)=>LocateParts();
        Get<Button>("Usb").Click+=(s,e)=>UsbDialog();
        Get<Button>("Builtin").Click+=(s,e)=>StartBuiltin(false);
        Get<Button>("Extended").Click+=(s,e)=>StartBuiltin(true);
        run.Click+=(s,e)=>Start();settings.Click+=(s,e)=>SelectTool();import.Click+=(s,e)=>OpenReport();
        stop.Click+=(s,e)=>{if(builtin!=null){CancelBuiltin();return;}stopping=true;Interrupt();UpdateState();};
        Get<Button>("Send").Click+=(s,e)=>{int i;if(session!=null && int.TryParse(index.Text,out i)&&i>0)session.Send(i.ToString()+"\r");};
        ui.Closing+=(s,e)=>{if(builtin!=null){e.Cancel=true;CancelBuiltin();return;}if(session!=null){e.Cancel=true;stopping=true;Interrupt();UpdateState();}};
        tick.Tick+=(s,e)=>{if(builtin!=null)clock.Text=elapsed.Elapsed.ToString(@"mm\:ss");else Drain();};
        new Application().Run(ui);
    }
    void SetBusy(bool busy) {
        Get<Button>("Extended").IsEnabled=Get<Button>("Builtin").IsEnabled=Get<Button>("Usb").IsEnabled=run.IsEnabled=import.IsEnabled=settings.IsEnabled=!busy;
        if(busy)Get<Button>("Board").Visibility=Visibility.Collapsed;
        stop.IsEnabled=busy;
    }
    void CancelBuiltin(){
        builtin.Cancel();stop.IsEnabled=false;state.Text="停止処理中";
    }
    async void StartBuiltin(bool extended){
        builtin=new CancellationTokenSource();
        var token=builtin.Token;
        SetBusy(true);log.Clear();clock.Text="00:00";device.Text="ハードウェアGPUを確認中";
        title.Text="内蔵診断　·　Direct3D 11";state.Text="検査中";
        log.AppendText(extended?"広域検査　／　8パターン\n":"検査領域 64 MiB　／　4パターン\n");
        elapsed.Restart();tick.Start();
        try{
            int checkedMiB=await Task.Run(()=>MemoryTest.Run(token,
                name=>ui.Dispatcher.Invoke(new Action(()=>device.Text=name)),
                line=>ui.Dispatcher.Invoke(new Action(()=>{log.AppendText(line+"\n");log.ScrollToEnd();})),false,extended));
            state.Text=token.IsCancellationRequested?"途中停止":checkedMiB+" MiB 完走 · 不一致なし";
        }catch(OperationCanceledException){state.Text="途中停止";}
        catch(MemoryTest.Mismatch){state.Text="データ不一致";log.ScrollToEnd();}
        catch(Exception ex){state.Text="検査未完了";log.AppendText(string.Format("Direct3D 11  0x{0:X8}  {1}\n",ex.HResult,ex.Message));}
        finally{elapsed.Stop();tick.Stop();clock.Text=elapsed.Elapsed.ToString(@"mm\:ss");builtin.Dispose();builtin=null;SetBusy(false);}
    }
    bool SelectTool() {
        var dlg=new OpenFileDialog{Title="公式リリースから取得した memtest_vulkan を選択",Filter="memtest_vulkan |memtest_vulkan*.exe"};
        if(dlg.ShowDialog(ui)!=true)return false;
        if(!Regex.IsMatch(Path.GetFileName(dlg.FileName),@"^memtest_vulkan[\w.-]*\.exe$",RegexOptions.IgnoreCase)){MessageBox.Show(ui,"memtest_vulkan の実行ファイルを選択してください。");return false;}
        toolPath=dlg.FileName;
        try{Directory.CreateDirectory(Path.GetDirectoryName(config));File.WriteAllText(config,toolPath);}catch(Exception ex){MessageBox.Show(ui,ex.Message);}
        title.Text="検査ツール  ·  "+Path.GetFileName(toolPath);return true;
    }
    internal static string[] UsbReports(string root) {
        string[] names={@"home\report",@"home\report.txt",@"home\mods.log","report","report.txt","mods.log"};
        return names.Select(n=>Path.Combine(root,n)).Where(File.Exists).ToArray();
    }
    void UsbDialog() {
        var window=new Window {Owner=ui,Title="MATS / MODS　診断USB",Width=540,SizeToContent=SizeToContent.Height,
            ResizeMode=ResizeMode.NoResize,WindowStartupLocation=WindowStartupLocation.CenterOwner,
            Background=ui.Background,Foreground=ui.Foreground,FontFamily=ui.FontFamily,Resources=ui.Resources};
        var box=new StackPanel {Margin=new Thickness(22)};
        window.Content=box;
        box.Children.Add(new TextBlock {Text="診断USBで検査",FontSize=23});
        box.Children.Add(new TextBlock {Text="準備済みの診断USBと、その版に対応するGPU・起動方式が必要です。作業を保存し、USBの説明に沿ってブートメニューから起動してください。記事の455.127環境はレガシー起動用です。",TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,8,0,10)});
        var recovery=new Button {Content="Windows の回復設定を開く",HorizontalAlignment=HorizontalAlignment.Left};
        recovery.Click+=(sender,args)=>{try{Process.Start(new ProcessStartInfo("ms-settings:recovery"){UseShellExecute=true});}catch(Exception ex){MessageBox.Show(window,ex.Message);}};
        box.Children.Add(recovery);
        box.Children.Add(new TextBlock {Text="Windowsに戻ったら、診断USBのドライブまたは結果フォルダーを選んでください。",TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,20,0,8)});
        var browse=new Button {Content="診断USBから結果を探す",HorizontalAlignment=HorizontalAlignment.Left};
        browse.Click+=(sender,args)=>{
            using(var picker=new System.Windows.Forms.FolderBrowserDialog {Description="診断USBのドライブまたは結果フォルダーを選択",ShowNewFolderButton=false,RootFolder=Environment.SpecialFolder.MyComputer}) {
                if(picker.ShowDialog()!=System.Windows.Forms.DialogResult.OK)return;
                var matches=UsbReports(picker.SelectedPath);
                string path;
                if(matches.Length==1)path=matches[0];
                else {
                    var file=new OpenFileDialog {Title=matches.Length==0?"診断ログを指定":"読み込む診断ログを選択",InitialDirectory=matches.Length==0?picker.SelectedPath:Path.GetDirectoryName(matches[0]),Filter="診断ログ|report;*.txt;*.log|すべてのファイル|*.*"};
                    if(file.ShowDialog(window)!=true)return;
                    path=file.FileName;
                }
                window.Close();LoadReport(path);
            }
        };
        box.Children.Add(browse);window.ShowDialog();
    }
    internal static string MapParts(string text,string[] channels,out string board){
        var rows=text.Split(new[]{'\r','\n'},StringSplitOptions.RemoveEmptyEntries)
            .Select(r=>r.Trim()).Where(r=>r.Length>0&&!r.StartsWith("#")).ToArray();
        if(rows.Length<2)throw new FormatException("基板情報とチャネルの行が必要です。");
        var header=rows[0].Split('\t');
        if(header.Length!=4||header[0]!="BOARD"||header.Any(h=>string.IsNullOrWhiteSpace(h)))throw new FormatException("先頭行に BOARD、基板型番、リビジョン、資料名をタブ区切りで指定してください。");
        board=header[1]+"  /  "+header[2]+"  /  "+header[3];
        var parts=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach(string row in rows.Skip(1)){
            var fields=row.Split('\t');
            if(fields.Length!=2||!Regex.IsMatch(fields[0],@"^FBIO[A-Z]\d+$",RegexOptions.IgnoreCase)||string.IsNullOrWhiteSpace(fields[1])||parts.ContainsKey(fields[0]))
                throw new FormatException("対応表に不正な行または重複したチャネルがあります。");
            parts.Add(fields[0],fields[1].Trim());
        }
        return string.Join(Environment.NewLine,channels.Select(c=>c+" → "+(parts.ContainsKey(c)?parts[c]:"対応表に記載なし")));
    }
    void LocateParts(){
        var file=new OpenFileDialog{Title="この基板のチャネル・部品対応表を選択",Filter="タブ区切り対応表|*.tsv;*.txt"};
        if(file.ShowDialog(ui)!=true)return;
        try{
            if(new FileInfo(file.FileName).Length>256*1024)throw new IOException("256 KiB以下の対応表を選択してください。");
            string board;string candidates=MapParts(File.ReadAllText(file.FileName),faultChannels,out board);
            if(MessageBox.Show(ui,board+"\n\nこのログの実機と基板型番・リビジョンが一致しますか？","基板の照合",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
            MessageBox.Show(ui,board+"\n\n"+candidates+"\n\n該当チャネルに接続された部品候補です。原因には配線やGPU側も含まれます。","基板上の部品候補");
        }catch(Exception ex){MessageBox.Show(ui,ex.Message);}
    }
    void OpenReport() {
        var dlg=new OpenFileDialog{Title="MATS / MODS の診断ログを開く",Filter="診断ログ|report;*.txt;*.log|すべてのファイル|*.*"};
        if(dlg.ShowDialog(ui)!=true)return;
        LoadReport(dlg.FileName);
    }
    void LoadReport(string path) {
        try{
            if(new FileInfo(path).Length>16*1024*1024)throw new IOException("16 MB以下のログを選択してください。");
            string raw=File.ReadAllText(path);
            faultChannels=Reports.FaultChannels(raw);Get<Button>("Board").Visibility=faultChannels.Length>0?Visibility.Visible:Visibility.Collapsed;
            state.Text=Reports.Analyze(raw);device.Text="読み込み元  ·  "+Path.GetFileName(path);clock.Text="—";
            title.Text="MATS / MODS　原文";log.Text=raw;log.ScrollToHome();
        }catch(Exception ex){MessageBox.Show(ui,ex.Message);}
    }
    void Start() {
        if(!File.Exists(toolPath)&&!SelectTool())return;
        session=new Terminal();error=standard=fault=stopping=interruptSent=answered=false;carry=tail="";
        log.Clear();title.Text="memtest_vulkan　ライブ出力";device.Text="対象GPUを確認中";state.Text="起動中";clock.Text="00:00";
        SetBusy(true);
        session.Received=chunk=>{lock(pending)pending.Append(chunk);};
        session.Ended=code=>ui.Dispatcher.BeginInvoke(new Action(()=>Finish(code)));
        try{session.Start(toolPath);elapsed.Restart();tick.Start();}
        catch(Exception ex){fault=true;log.Text=ex.Message;Finish(1);}
    }
    void Interrupt(){
        if(interruptSent)return;
        interruptSent=true;interruptAt=elapsed.Elapsed;stop.IsEnabled=false;session.Send("\x03");
    }
    void UpdateState(){
        state.Text=error?"エラー検出":fault?"実行エラー":stopping?"停止処理中":standard?"標準検査完了":"検査中";
    }
    void Drain() {
        clock.Text=elapsed.Elapsed.ToString(elapsed.Elapsed.TotalHours>=1?@"hh\:mm\:ss":@"mm\:ss");
        string raw;
        lock(pending){raw=carry+pending.ToString();pending.Clear();}
        // Preserve escape sequences split across pipe reads.
        var partial=Regex.Match(raw,@"\x1B(?:\[[0-?]*[ -/]*|\][^\x07\x1B]*)?$");
        carry=partial.Success?partial.Value:"";if(partial.Success)raw=raw.Substring(0,partial.Index);
        raw=Regex.Replace(raw,@"\x1B(?:\][^\x07\x1B]*(?:\x07|\x1B\\)|\[[0-?]*[ -/]*[@-~]|[@-Z\\-_])","");
        raw=raw.Replace("\r\n","\n").Replace("\r","\n");
        if(raw.Length>0){
            string scan=tail+raw;tail=scan.Substring(Math.Max(0,scan.Length-1000));
            log.AppendText(raw);if(log.Text.Length>160000)log.Text=log.Text.Substring(log.Text.Length-120000);log.ScrollToEnd();
            Match gpu=Regex.Match(scan,@"(?im)(?:Testing|test of)\s+\d+:\s*([^\n]{3,180})");
            if(gpu.Success)device.Text=gpu.Groups[1].Value.Trim();
            error|=Regex.IsMatch(scan,@"(?i)Error found\.|testing FAILed");
            fault|=Regex.IsMatch(scan,@"(?i)early exit during init|Runtime error:");
            if(Regex.IsMatch(scan,@"(?i)standard [^\n]{0,50}test PASSed")){standard=true;Interrupt();}
            if(!answered && Regex.IsMatch(scan,@"(?i)press any key")){answered=true;session.Send("\r");}
            if(scan.IndexOf("Override index",StringComparison.OrdinalIgnoreCase)>=0)Get<StackPanel>("Picker").Visibility=Visibility.Visible;
            if(gpu.Success)Get<StackPanel>("Picker").Visibility=Visibility.Collapsed;
            UpdateState();
        }
        if(interruptSent && elapsed.Elapsed-interruptAt>TimeSpan.FromSeconds(5))session.Dispose();
    }
    void Finish(uint code){
        tick.Stop();Drain();elapsed.Stop();
        state.Text=error?"エラー検出":fault?"起動・実行失敗":stopping?"途中停止":standard?"標準検査完了 · エラー検出なし":code!=0?"起動・実行失敗":"終了 · 完走は未確認";
        session=null;SetBusy(false);
        Get<StackPanel>("Picker").Visibility=Visibility.Collapsed;
    }
}
