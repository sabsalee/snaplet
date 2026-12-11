using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Capture.Core;
using Capture.Windows.Platform;

namespace Capture.Windows.UI;

/// <summary>
/// Selection overlay on a synthetic monitor image plus settings migration and QR decoding.
/// Drives the overlay's own key handler and pointer state; it is not physical mouse/keyboard or multi-monitor DPI testing.
/// </summary>
internal static class SelectionSmokeTest
{
    internal static void Run(string directory)
    {
        var checks=new List<string>();void Check(bool value,string label){if(!value)throw new InvalidOperationException("Selection check failed: "+label);checks.Add(label);}

        // --- settings migration -------------------------------------------------------------
        const string v1="""{"AutoUpdate":true,"CopyAfterCapture":false,"SaveAfterCapture":false,"ShowPreview":true,"ClosePreviewOutside":true,"SaveFolder":"C:\\Shots","Hotkeys":[{"Command":"region","Key":"Q","Modifiers":"Control, Alt"},{"Command":"window","Key":"D2","Modifiers":"Control, Shift"},{"Command":"display","Key":"D3","Modifiers":"Control, Shift"},{"Command":"delayed","Key":"D4","Modifiers":"Control, Shift"},{"Command":"last","Key":"D5","Modifiers":"Control, Shift"},{"Command":"repeat","Key":"D6","Modifiers":"Control, Shift"}]}""";
        var migrated=SettingsStore.Parse(v1,out var warning);
        Check(migrated.SchemaVersion==AppSettings.CurrentSchema && warning is null,"0.8 settings migrate silently to the current schema");
        Check(migrated.Hotkeys.Count==AppSettings.Commands.Count && migrated.Hotkeys.Select(h=>h.Command).SequenceEqual(AppSettings.Commands.Select(c=>c.Command)),"migration adds every new command in display order");
        Check(migrated.Hotkeys.Single(h=>h.Command=="region") is {Key:Key.Q,Modifiers:ModifierKeys.Control|ModifierKeys.Alt},"customised shortcut survives migration");
        Check(migrated.Hotkeys.Where(h=>h.Command is "desktop" or "pick-window" or "scroll" or "ocr" or "home").All(h=>!h.Assigned),"new commands start unassigned instead of taking keys from other apps");
        Check(!migrated.CopyAfterCapture && migrated.SaveFolder=="C:\\Shots","other stored preferences survive migration");
        Check(migrated.AfterCapture==AfterCaptureAction.Popup && migrated.ShowPreview is null,"an enabled 0.8 preview becomes the pointer-side popup");
        var noPreview=SettingsStore.Parse("""{"SchemaVersion":2,"ShowPreview":false}""",out _);
        Check(noPreview.AfterCapture==AfterCaptureAction.None && !System.Text.Json.JsonSerializer.Serialize(noPreview).Contains("ShowPreview",StringComparison.Ordinal),"a disabled preview migrates to showing nothing and the legacy field is not written back");
        Check(SettingsStore.Parse("""{"AfterCapture":"Editor"}""",out _).AfterCapture==AfterCaptureAction.Editor,"the editor choice round-trips");
        Check(!migrated.LaunchAtLogin && !migrated.TrayNoticeShown,"sign-in start stays off until chosen, and upgraded users see the tray notice once");
        Check(SettingsStore.Parse("""{"LaunchAtLogin":true,"TrayNoticeShown":true}""",out _) is {LaunchAtLogin:true,TrayNoticeShown:true},"sign-in start and the tray notice flag round-trip");
        Check(Capture.Windows.Platform.StartupRegistration.Command(@"C:\Users\a b\AppData\Local\Snaplet\current\Snaplet.exe")=="\"C:\\Users\\a b\\AppData\\Local\\Snaplet\\current\\Snaplet.exe\" --background","the Run value quotes a path with spaces");
        var conflicted=SettingsStore.Parse("""{"SaveFolder":"relative","Hotkeys":[{"Command":"region","Key":"D1","Modifiers":"Control, Shift"},{"Command":"ocr","Key":"D1","Modifiers":"Control, Shift"},{"Command":"bogus","Key":"F1","Modifiers":"Control"},{"Command":"region","Key":"F2","Modifiers":"Control"}]}""",out var conflictWarning);
        Check(conflicted.Hotkeys.Single(h=>h.Command=="region").Key==Key.D1 && !conflicted.Hotkeys.Single(h=>h.Command=="ocr").Assigned,"duplicate shortcut keeps the first command and unassigns the second");
        Check(conflicted.Hotkeys.All(h=>h.Command!="bogus") && conflictWarning is not null,"unknown commands are dropped with a visible warning");
        Check(conflicted.Hotkeys.Single(h=>h.Command=="window").Key==Key.D2,"missing default commands are restored with their default keys");
        Check(Path.IsPathFullyQualified(conflicted.SaveFolder),"relative save folder falls back to the default absolute folder");
        Check(SettingsStore.Parse("{}",out _).Hotkeys.Count(h=>h.Assigned)==7,"empty file yields the seven default shortcuts");
        Check(AppSettings.Commands[0].Command=="toolbar" && SettingsStore.Parse("{}",out _).Hotkeys.Single(h=>h.Command=="toolbar") is {Key:Key.D7,Modifiers:ModifierKeys.Control|ModifierKeys.Shift},"the capture toolbar leads the shortcut list with Ctrl+Shift+7");
        Check(migrated.Hotkeys.Single(h=>h.Command=="toolbar").Key==Key.D7,"settings from before the toolbar existed get its default shortcut");
        var schema3=SettingsStore.Parse("""{"SchemaVersion":3,"Hotkeys":[{"Command":"toolbar","Key":"None","Modifiers":"None"}]}""",out var schema3Warning);
        Check(schema3.Hotkeys.Single(h=>h.Command=="toolbar").Key==Key.D7 && schema3Warning is null,"an unassigned toolbar shortcut from schema 3 picks up the new default silently");
        var taken=SettingsStore.Parse("""{"SchemaVersion":3,"Hotkeys":[{"Command":"toolbar","Key":"None","Modifiers":"None"},{"Command":"ocr","Key":"D7","Modifiers":"Control, Shift"}]}""",out _);
        Check(!taken.Hotkeys.Single(h=>h.Command=="toolbar").Assigned && taken.Hotkeys.Single(h=>h.Command=="ocr").Key==Key.D7,"the toolbar default never takes a key the user gave another command");
        var chosen=SettingsStore.Parse("""{"SchemaVersion":4,"Hotkeys":[{"Command":"toolbar","Key":"None","Modifiers":"None"}]}""",out _);
        Check(!chosen.Hotkeys.Single(h=>h.Command=="toolbar").Assigned,"a toolbar shortcut cleared on schema 4 stays cleared");
        Check(SettingsStore.Parse("{}",out _).IconAction==IconAction.Toolbar && SettingsStore.Parse("""{"IconAction":"Home"}""",out _).IconAction==IconAction.Home,"the icon opens the capture toolbar by default and the main window choice round-trips");
        Check(new HotkeyBinding("ocr",Key.None,ModifierKeys.None).ToString()=="미지정","unassigned binding is labelled");

        // --- QR -----------------------------------------------------------------------------
        QrReader.RunSelfTest();Check(true,"QR encode → WPF bitmap → decode round trip, blank image yields nothing");

        // --- overlay ------------------------------------------------------------------------
        var image=ImageActions.Demo();
        var display=new DisplayInfo(0,new Native.RECT{Left=0,Top=0,Right=image.PixelWidth,Bottom=image.PixelHeight},new Native.RECT{Left=0,Top=0,Right=image.PixelWidth,Bottom=image.PixelHeight},"synthetic");
        SelectionResult? result=null;bool completed=false;
        var overlay=new SelectionWindow(display,image,null,new SelectionOptions(true,true,"검사"));
        overlay.Completed+=r=>{result=r;completed=true;};
        try {
            overlay.Show();overlay.UpdateLayout();
            // Loupe follows the pointer and reports exact coordinates and colour of the source pixel.
            overlay.SimulatePointer(130,360);overlay.UpdateLayout();
            var expected=PixelProbe.Hex(Pixel(image,130,360));
            Check(overlay.LoupeText.Contains("X 130") && overlay.LoupeText.Contains("Y 360") && overlay.LoupeText.Contains(expected),"loupe shows pointer pixel coordinates and colour "+expected);
            Shot(overlay,directory,"selection-loupe");
            overlay.SimulatePointer(250,450,showRuler:true);overlay.UpdateLayout();
            Check(overlay.RulerText.StartsWith("가로 "),"ruler reports the colour run under the pointer");
            Shot(overlay,directory,"selection-ruler");
            overlay.SimulatePointer(250,450,showRuler:false);

            // Adjust state: keys move, resize and grow in exact monitor pixels.
            overlay.SimulateSelect(new PixelRect(100,320,340,280),adjust:true);
            Check(overlay.State is ({X:100,Y:320,Width:340,Height:280},true),"adjust state keeps the drawn rectangle");
            overlay.SimulateKey(Key.Right);Check(overlay.State.Selection.X==101,"arrow key moves the selection by one pixel");
            overlay.SimulateKey(Key.Left);overlay.SimulateKey(Key.OemCloseBrackets);Check(overlay.State.Selection==new PixelRect(99,319,342,282),"] grows every side by one pixel");
            overlay.SimulateKey(Key.OemOpenBrackets);Check(overlay.State.Selection==new PixelRect(100,320,340,280),"[ shrinks back");
            Shot(overlay,directory,"selection-adjust");
            // Smart fit trims the uniform panel margin down to the first card (anti-aliased corners allow one pixel).
            overlay.SimulateKey(Key.A);var fit=overlay.State.Selection;
            Check(Math.Abs(fit.X-120)<=1 && Math.Abs(fit.Y-340)<=1 && Math.Abs(fit.Width-290)<=2 && Math.Abs(fit.Height-240)<=2,$"A fits the selection to content (got {fit})");
            Shot(overlay,directory,"selection-fit");
            overlay.SimulateKey(Key.Enter);
            Check(completed && result?.Region is Int32Rect r && r.X==fit.X && r.Y==fit.Y && r.Width==fit.Width && r.Height==fit.Height,"Enter returns the adjusted rectangle in desktop pixels");
        } finally {overlay.Close();}

        completed=false;result=null;
        SelectionResult? modeResult=null;
        var barred=new SelectionWindow(display,image,null,new SelectionOptions(true,false,null,true,"region"));barred.Completed+=r=>modeResult=r;
        try {
            barred.Show();barred.UpdateLayout();Check(barred.HasModeBar,"the all-in-one bar appears when it is turned on");Shot(barred,directory,"selection-modebar");
            barred.SimulateMode("영역");Check(modeResult is null,"choosing the current mode keeps the overlay open");
            barred.SimulateMode("창");Check(modeResult?.NextCommand=="pick-window","choosing another mode asks the app to run it");
        } finally {barred.Close();SelectionWindow.ResetRatioForTest();}
        Check(!new SelectionWindow(display,image,null,new SelectionOptions()).HasModeBar,"the bar stays off by default");
        var notice=new SelectionWindow(display,image,null,new SelectionOptions());
        try {
            notice.Show();notice.UpdateLayout();notice.ShowNotice("#FFFFFF","클립보드에 복사됨",Colors.White);notice.UpdateLayout();
            Check(notice.LastToast=="#FFFFFF · 클립보드에 복사됨","a colour copy shows the value and what happened on two lines");Shot(notice,directory,"selection-toast");
            notice.ShowNotice("측정자 켜짐 · 포인터 아래 같은 색 범위를 잽니다");Check(notice.LastToast.StartsWith("측정자 켜짐 · "),"title · detail text splits into the card's two lines");
        } finally {notice.Close();}

        // --- frozen and live selection ------------------------------------------------------
        SelectionResult? liveResult=null;
        var live=new SelectionWindow(display,null,null,new SelectionOptions(true,true,"검사"));live.Completed+=r=>liveResult=r;
        try {
            live.Show();live.UpdateLayout();
            Check(live.AllowsTransparency && live.Background is SolidColorBrush {Color.A:>0},"the live overlay shows the screen through it and still takes the mouse");
            live.SimulatePointer(130,360,showRuler:true);live.UpdateLayout();
            Check(live.LoupeText=="" && live.RulerText=="","the live overlay has no loupe or ruler because no pixels were captured");
            live.SimulateKey(Key.Tab);live.SimulateKey(Key.C);live.SimulateKey(Key.R);live.SimulateKey(Key.A);
            Check(liveResult is null,"pixel tools explain themselves on the live overlay instead of failing");
            live.SimulatePointer(130,360);
            live.SimulateSelect(new PixelRect(100,320,340,280),adjust:true);
            live.SimulateKey(Key.A);Check(live.State.Selection==new PixelRect(100,320,340,280),"A leaves a live selection untouched");
            live.SimulateKey(Key.F);Check(liveResult is null && live.State.Adjusting,"F does not throw away a selection being adjusted");
            live.SimulateKey(Key.Right);Check(live.State.Selection.X==101,"arrow keys still adjust a live selection");
            live.SimulateKey(Key.Enter);Check(liveResult?.Region is Int32Rect {X:101,Y:320,Width:340,Height:280},"a live selection returns its rectangle in desktop pixels");
        } finally {live.Close();}
        foreach(var (background,label) in new[]{(image,"frozen"),((BitmapSource?)null,"live")}) {
            SelectionResult? toggled=null;
            var overlay2=new SelectionWindow(display,background,null,new SelectionOptions(Command:"scroll"));overlay2.Completed+=r=>toggled=r;
            try {overlay2.Show();overlay2.UpdateLayout();overlay2.SimulateKey(Key.F);Check(toggled is {NextCommand:"scroll",ToggleLive:true},"F on the "+label+" overlay reopens the same capture with the other mode");}
            finally {overlay2.Close();}
        }
        SelectionResult? barToggle=null;
        var liveBar=new SelectionWindow(display,null,null,new SelectionOptions(true,false,null,true,"region"));liveBar.Completed+=r=>barToggle=r;
        try {
            liveBar.Show();liveBar.UpdateLayout();Shot(liveBar,directory,"selection-live");
            liveBar.SimulateMode("실시간");Check(barToggle is null,"choosing the current selection mode keeps the overlay open");
            liveBar.SimulateMode("고정");Check(barToggle is {NextCommand:"region",ToggleLive:true},"the bar switches selection mode");
        } finally {liveBar.Close();SelectionWindow.ResetRatioForTest();}
        SelectionResult? recordChoice=null;
        var recordBar=new SelectionWindow(display,null,null,new SelectionOptions(true,false,"녹화할 영역을 고르세요 · Enter는 화면 전체",true,"record"));recordBar.Completed+=r=>recordChoice=r;
        try {
            recordBar.Show();recordBar.UpdateLayout();Shot(recordBar,directory,"selection-record");
            recordBar.SimulateMode("녹화");Check(recordChoice is null,"choosing recording again keeps the recording overlay open");
            recordBar.SimulateMode("고정");Check(recordChoice is null,"recording offers no frozen mode: it always watches the live screen");
            recordBar.SimulateKey(Key.F);Check(recordChoice is null,"F does not freeze the screen while choosing a recording area");
            recordBar.SimulateMode("영역");Check(recordChoice?.NextCommand=="region","the bar switches from recording back to a screenshot");
        } finally {recordBar.Close();SelectionWindow.ResetRatioForTest();}
        Check(!SettingsStore.Parse("{}",out _).LiveSelection && SettingsStore.Parse("""{"LiveSelection":true}""",out _).LiveSelection,"selection stays frozen by default and the live choice round-trips");

        var cancel=new SelectionWindow(display,image,null,new SelectionOptions());cancel.Completed+=r=>{result=r;completed=true;};
        try {cancel.Show();cancel.UpdateLayout();cancel.SimulateKey(Key.Escape);Check(completed && result is null,"Esc cancels without a result");}
        finally {cancel.Close();}

        completed=false;result=null;
        var whole=new SelectionWindow(display,image,null,new SelectionOptions());whole.Completed+=r=>{result=r;completed=true;};
        try {whole.Show();whole.UpdateLayout();whole.SimulateKey(Key.Enter);Check(completed && result?.Region is Int32Rect {Width:1200,Height:760},"Enter without a selection captures the whole monitor");}
        finally {whole.Close();}

        // --- pointer compositing and window framing -----------------------------------------
        var white=BitmapSource.Create(20,20,96,96,PixelFormats.Bgra32,null,Enumerable.Repeat((byte)255,20*20*4).ToArray(),80);
        var redPx=new byte[4*4*4];for(int i=0;i<redPx.Length;i+=4){redPx[i+2]=255;redPx[i+3]=255;}
        var pointer=new CursorSnapshot(BitmapSource.Create(4,4,96,96,PixelFormats.Bgra32,null,redPx,16),10,10);
        var framed=pointer.DrawOnto(new CapturedFrame(white,5,5,"test"));
        var at=new byte[4];framed.Image.CopyPixels(new Int32Rect(5,5,1,1),at,4,0);
        Check(at[2]==255 && at[1]==0 && framed.X==5,"pointer is drawn at its desktop position relative to the frame");
        var away=new CapturedFrame(white,100,100,"test");Check(ReferenceEquals(pointer.DrawOnto(away),away),"pointer outside the frame leaves it untouched");
        foreach(var style in new[]{WindowCaptureStyle.Shadow,WindowCaptureStyle.Backdrop}) {
            var b=App.WindowBackdrop(style);Check(b.IsValid && b.Enabled,"window style "+style+" maps to a valid backdrop");
            Check(Capture.Windows.Editor.BackdropRenderer.Compose(white,b).PixelWidth==20+2*b.PaddingPixels,"window style "+style+" frames the window");
        }

        // --- command line / deep links ------------------------------------------------------
        Check(CommandChannel.Parse(["--command","region"])=="region" && CommandChannel.Parse(["/command","OCR"])=="ocr","command-line switch selects a known command");
        Check(CommandChannel.Parse(["snaplet://region"])=="region" && CommandChannel.Parse(["snaplet://capture/pick-window"])=="pick-window","snaplet:// links map to commands");
        Check(CommandChannel.Parse(["snaplet://delete-everything"]) is null && CommandChannel.Parse(["--command","C:\\x.png"]) is null && CommandChannel.Parse(["photo.png"]) is null,"unknown commands and paths are ignored");

        // --- optional on-disk history -----------------------------------------------------
        var historyFolder=Path.Combine(directory,"history-check");HistoryStore.Clear(historyFolder);
        for(int i=0;i<HistoryStore.DiskLimit+1;i++)HistoryStore.Save(white,historyFolder);
        Thread.Sleep(3);var newest=HistoryStore.Save(white,historyFolder);
        Check(Directory.GetFiles(historyFolder,"*.png").Length==HistoryStore.DiskLimit && HistoryStore.Entries(historyFolder)[0].Path==newest,"history keeps only the newest captures on disk");
        Check(HistoryStore.Load(historyFolder).Count==HistoryStore.Limit,"startup loads only the recent few captures");
        File.WriteAllText(Path.Combine(historyFolder,Capture.Core.HistoryNames.Create(DateTime.UtcNow.AddHours(1),"broken")),"not a png");
        Check(HistoryStore.Load(historyFolder).Count==HistoryStore.Limit,"unreadable history files are skipped without failing");
        HistoryStore.Clear(historyFolder);Check(!Directory.Exists(historyFolder),"turning history off deletes the stored captures");

        // --- editor crop precision reuses the same arithmetic --------------------------------
        var surface=new Capture.Windows.Editor.EditorSurface(image,new EditableDocument(image.PixelWidth,image.PixelHeight)) {CropTool=true,PendingCrop=new RectD(100,320,340,280)};
        Check(surface.FitCropToContent() && surface.PendingCrop is RectD c && Math.Abs(c.X-120)<=1 && Math.Abs(c.Width-290)<=2,"editor A fits the pending crop to content");
        var fitted=surface.PendingCrop!.Value;
        surface.NudgeCrop(1,0,false);Check(surface.PendingCrop!.Value.X==fitted.X+1,"editor arrow moves the pending crop by one pixel");
        surface.NudgeCrop(10,0,true);Check(surface.PendingCrop!.Value.Width==fitted.Width+10,"editor Alt+arrow resizes the pending crop");
        surface.GrowCrop(1);Check(surface.PendingCrop!.Value.X==fitted.X,"editor ] grows the pending crop");

        File.WriteAllText(Path.Combine(directory,"selection-smoke.json"),JsonSerializer.Serialize(new{component="selection overlay, settings migration, QR",passed=checks.Count,checks,
            limitations=new[]{"Overlay keys and pointer are driven through the overlay's handlers, not physical input","Single synthetic monitor; mixed-DPI multi-monitor selection is not covered"}},new JsonSerializerOptions{WriteIndented=true}));
    }
    private static ColorRgba Pixel(BitmapSource image,int x,int y)
    {
        var px=new byte[4];new FormatConvertedBitmap(image,PixelFormats.Bgra32,null,0).CopyPixels(new Int32Rect(x,y,1,1),px,4,0);return PixelProbe.At(px,1,0,0);
    }
    private static void Shot(Window window,string directory,string name)
    {
        var content=(FrameworkElement)window.Content;
        var bitmap=new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth),(int)Math.Ceiling(content.ActualHeight),96,96,PixelFormats.Pbgra32);bitmap.Render(content);
        var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));using var file=File.Create(Path.Combine(directory,"ui-"+name+".png"));encoder.Save(file);
    }
}
