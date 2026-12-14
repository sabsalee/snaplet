using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Capture.Windows.Editor;
using Capture.Windows.Platform;
using Capture.Windows.Updates;

namespace Capture.Windows;

public partial class App : Application
{
    private UpdateService? updates;
    private readonly DispatcherTimer updatePoll=new() {Interval=TimeSpan.FromHours(6)};
    private Mutex? singleton;
    private EventWaitHandle? wake;
    private RegisteredWaitHandle? wakeRegistration;
    private HotkeyService? hotkeys;
    private TrayIcon? tray;
    private AppSettings settings=new();
    /// <summary>F or the bar switches frozen/live until the app restarts or the setting is saved.</summary>
    private bool? liveOverride;
    private readonly CaptureEngine engine=new();
    private readonly List<PreviewWindow> previews=[];
    private readonly List<BitmapSource> history=[];
    /// <summary>When each capture in memory was taken and, once written, its file in the disk history.</summary>
    private sealed class HistoryRecord{public DateTime When=DateTime.Now;public string? Path;}
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<BitmapSource,HistoryRecord> historyRecords=[];
    private GalleryWindow? gallery;
    private readonly Dictionary<BitmapSource,EditorWindow> editors=[];
    /// <summary>A framed window capture remembers the bare window, so the editor can still change or remove its background.</summary>
    private sealed record FramedWindow(BitmapSource Window,Capture.Core.Backdrop Backdrop);
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<BitmapSource,FramedWindow> framedWindows=[];
    private HomeWindow? home;
    private SettingsWindow? preferences;
    private bool capturing;
    private int backgroundExports;
    private bool quitting;
    private long captureRevision;
    private ManualScrollWindow? scrollWindow;
    private Int32Rect? repeatRegion;
    private string? repeatMonitor;
    private Native.RECT? repeatMonitorBounds;
    private CancellationTokenSource? activeCapture;
    private readonly CancellationTokenSource commandListener=new();
    private readonly TextBlock status=new() {Foreground=Brushes.LightSteelBlue,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,16,0,0)};

    protected override void OnStartup(StartupEventArgs e) {
        base.OnStartup(e);
        Resources["AppFont"]=UI.Ui.Font;
        // Rendering smoke tests run without global shortcuts, tray or screen capture permission.
        if(e.Args.FirstOrDefault() is "--update-integration" or "--verify-update"){_=UpdateIntegration.RunAsync(e.Args,Shutdown);return;}
        if(e.Args.FirstOrDefault() is "--record-probe" or "--record-inspect"){_=Recording.RecordingProbe.RunAsync(e.Args,Shutdown);return;}
        if(e.Args.Contains("--self-test")) {RunSelfTests(e.Args);return;}
        if(e.Args.Contains("--editor-demo")) {
            var editor=new EditorWindow(ImageActions.Demo(),closeOnDismiss:true);
            editor.Closed+=(_,_)=>Shutdown();editor.Show();return;
        }
        var forwarded=CommandChannel.Parse(e.Args);
        singleton=new Mutex(true,@"Local\Snaplet.Windows11.User",out var created);
        // The click that started this process gave it the right to take the foreground; pass that on to the running
        // instance, so the toolbar or window it opens gets keyboard focus instead of flashing on the taskbar.
        if(!created)Native.AllowSetForegroundWindow(Native.ASFW_ANY);
        if(!created && forwarded!=null && CommandChannel.Send(forwarded)){Shutdown();return;}
        if(!created){try{using var handle=EventWaitHandle.OpenExisting(@"Local\Snaplet.Windows11.Show");handle.Set();}catch(WaitHandleCannotBeOpenedException){}Shutdown();return;}
        wake=new EventWaitHandle(false,EventResetMode.AutoReset,@"Local\Snaplet.Windows11.Show");
        wakeRegistration=ThreadPool.RegisterWaitForSingleObject(wake,(_,_)=>Dispatcher.BeginInvoke(OpenFromIcon),null,Timeout.Infinite,false);
        settings=SettingsStore.Load(out var warning);ImageActions.NameTemplate=settings.FileNameTemplate;Editor.TextFonts.DefaultName=settings.DefaultTextFont;Editor.ColorPalette.Load(settings.SavedColors);
        Editor.BackdropStyles.Load(settings.SavedBackdrops);
        Editor.BackdropStyles.Changed+=()=>{try{var next=settings with{SavedBackdrops=Editor.BackdropStyles.Styles.ToList()};SettingsStore.Save(next);settings=next;}catch(Exception error) when(error is IOException or UnauthorizedAccessException){}};
        Editor.ColorPalette.Changed+=()=>{try{var next=settings with{SavedColors=Editor.ColorPalette.ToStored().ToList()};SettingsStore.Save(next);settings=next;}catch(Exception error) when(error is IOException or UnauthorizedAccessException){status.Text=error.Message;}};
        _=CommandChannel.ListenAsync(command=>Dispatcher.BeginInvoke(()=>_=RunCommandAsync(command)),commandListener.Token);
        if(settings.EnableDeepLinks)CommandChannel.SetProtocolRegistration(true);
        if(settings.LaunchAtLogin)StartupRegistration.Apply(true);
        updates=new UpdateService(new VelopackBackend());updates.Changed+=()=>{if(updates.Snapshot.Stage==UpdateStage.Ready && !capturing)status.Text=$"업데이트 {updates.Snapshot.TargetVersion} 준비됨 · 설정 → 업데이트에서 다시 시작하세요.";};
        updatePoll.Tick+=async(_,_)=>{if(settings.AutoUpdate)await updates.CheckAsync(true);};updatePoll.Start();
        _=CheckUpdatesAfterStartupAsync();
        try {
            hotkeys=new HotkeyService();hotkeys.Pressed+=(command,timestamp)=>_=RunCommandAsync(command,timestamp);hotkeys.TrayClicked+=ShowTrayMenu;hotkeys.TrayActivated+=OpenFromIcon;
            tray=new TrayIcon(hotkeys.Handle);
            // One key taken by another app must not take every other shortcut down with it.
            var failed=hotkeys.ApplyAvailable(settings.Hotkeys);
            if(failed.Count>0) {
                var names=AppSettings.Commands.ToDictionary(c=>c.Command,c=>c.Name);
                warning=(warning is null?"":warning+"\n")+"단축키 "+string.Join(", ",failed.Select(f=>$"{f.Binding}({names.GetValueOrDefault(f.Binding.Command,f.Binding.Command)})"))+"를 등록하지 못했습니다. 다른 앱이 쓰고 있을 수 있습니다. 나머지 단축키는 동작합니다. 설정 → 단축키에서 바꿔 주세요.";
            }
        } catch(Exception error){Error(error);}
        CleanDragFiles();
        try {
            var (recovered,lost)=Recording.RecordingRecovery.Run(settings.SaveFolder);
            if(recovered.Count>0)warning??=$"지난번에 끊긴 녹화 {recovered.Count}개를 복구해 저장 폴더에 두었습니다: {string.Join(", ",recovered.Select(Path.GetFileName))}";
            else if(lost>0)warning??=$"지난번에 끊긴 녹화 {lost}개는 재생할 수 없어 지웠습니다.";
        } catch(Exception error){warning??="끊긴 녹화를 확인하지 못했습니다: "+error.Message;}
        if(settings.KeepHistoryOnDisk){try{history.AddRange(HistoryStore.Load(loaded:(image,path,when)=>historyRecords.Add(image,new(){When=when,Path=path})));}catch(Exception error){warning??="최근 캡처를 불러오지 못했습니다: "+error.Message;}}
        if(e.Args.Contains("--demo")){var demo=ImageActions.Demo();Received(demo,"합성 데모 이미지",true);Edit(demo);}
        else if(forwarded!=null)Dispatcher.BeginInvoke(()=>_=RunCommandAsync(forwarded),DispatcherPriority.ApplicationIdle);
        // Started by hand (taskbar pin, Start menu, double-click) rather than at sign-in or after an update: open what the icon opens.
        else if(!e.Args.Contains("--background") && !e.Args.Any(File.Exists))Dispatcher.BeginInvoke(OpenFromIcon,DispatcherPriority.ApplicationIdle);
        // Snaplet lives in the tray. A start by hand, a second launch and the tray icon's left click open the capture toolbar
        // (or the main window, if chosen in settings); a start at sign-in or after an update stays quietly in the tray.
        if(warning is not null){status.Text=warning;tray?.Notify("Snaplet 확인 필요",warning);}
        else if(!settings.TrayNoticeShown && forwarded is null && !e.Args.Contains("--background"))ShowTrayNotice();
        foreach(var path in e.Args.Where(File.Exists)){try{OpenPath(path);}catch(Exception error){Error(error);}}
    }
    private async Task RunCommandAsync(string command,long? hotkeyTimestamp=null,EditorWindow? destination=null) {
        if(quitting)return;
        if(command=="scroll-add"){if(scrollWindow is not null)await scrollWindow.AddFrameAsync();return;}
        if(command=="scroll-finish"){scrollWindow?.Finish();return;}
        if(command=="last"){if(history.FirstOrDefault() is BitmapSource last)Edit(last);else ShowHome();return;}
        if(command=="home"){ShowHome();return;}
        if(command=="toolbar"){ShowCaptureToolbar();return;}
        if(command=="history"){ShowGallery();return;}
        // A recording shortcut pressed while recording controls that recording instead of starting another.
        if(command.StartsWith("record",StringComparison.Ordinal) && Recording.RecordingController.Active is {} active){if(command=="record-pause")active.TogglePause();else if(command=="record-draw")active.ToggleDrawing();else active.Stop();return;}
        if(command is "record-pause" or "record-draw")return;
        if(command=="record-screen"){var screen=Native.PointerDisplay();StartRecording(Recording.RecordingTarget.ForScreen(screen.Handle),new(screen.Bounds.Left,screen.Bounds.Top,screen.Bounds.Width,screen.Bounds.Height),screen);return;}
        if(scrollWindow is not null){scrollWindow.Message("스크롤 캡처가 진행 중입니다. F9 또는 완료 버튼으로 마쳐 주세요.");return;}
        if(capturing)return;
        capturing=true;activeCapture=new CancellationTokenSource();var token=activeCapture.Token;
        var hidden=new List<Window>();
        var clock=Stopwatch.StartNew();
        var diagnostics=new CaptureDiagnostics(command,hotkeyTimestamp);
        // The pointer is read before our windows hide or the overlay appears, so it matches what the user saw.
        var cursor=settings.IncludeCursor && command is not ("ocr" or "scroll")?CursorSnapshot.Capture():null;
        // Window capture always asks which window: the active one is rarely known for sure once a shortcut is pressed.
        if(command=="window")command="pick-window";
        bool windowCapture=false;string? nextCommand=null;
        try {
            foreach(Window window in Windows)if(window.IsVisible && window is not SelectionWindow){hidden.Add(window);window.Hide();}
            await Dispatcher.InvokeAsync(()=>{},DispatcherPriority.Render);
            // Wait for compositor presentation only when own windows were hidden.
            // A UI Render-priority callback alone does not synchronize DWM.
            if(hidden.Count>0) {var flushResult=await Task.Run(()=>Native.DwmFlush(),token);diagnostics.Mark(flushResult>=0?"compositorFlushReturnedMs":"compositorFlushFailedMs");}
            diagnostics.Mark("ownWindowsHiddenMs");
            if(command=="delayed") {status.Text="3초 후 현재 화면을 캡처합니다…";await Task.Delay(3000,token);}
            CapturedFrame result;
            if(command is "region" or "pick-window" or "scroll" or "ocr" or "record" or "record-window") {
                var displays=Native.Displays();
                var targets=command is "pick-window" or "record-window"?Native.Windows():null;
                // Live selection takes its shot after the choice is made. Picking a window always captures the window afresh, so it stays frozen.
                // Recording always starts from the live screen; picking a window stays frozen so the choice is stable.
                bool live=command=="record" || (liveOverride??settings.LiveSelection) && command is not ("pick-window" or "record-window");
                var shots=live?[]:await Task.WhenAll(displays.Select(d=>engine.CaptureMonitorAsync(d.Handle,token)));
                if(!live)diagnostics.Frames(shots);
                var purpose=command switch {"ocr"=>"텍스트·QR 인식","scroll"=>"스크롤 캡처 영역","pick-window"=>"캡처할 창을 클릭하세요","record"=>"녹화할 영역을 고르세요 · Enter는 화면 전체","record-window"=>"녹화할 창을 클릭하세요",_=>destination!=null?"편집 중인 이미지에 추가":null};
                var options=new SelectionOptions(settings.ShowLoupe,settings.AdjustSelectionBeforeCapture || command=="scroll",purpose,settings.ShowCaptureModeBar && destination==null,command);
                var selection=await SelectAsync(displays,shots,targets,token,diagnostics,options);
                if(selection is null)return;
                if(selection.NextCommand is string chosen){if(selection.ToggleLive)liveOverride=!live;nextCommand=chosen;return;}
                if(command is "record" or "record-window") {
                    if(selection.Window!=0) {
                        var bounds=Recording.RecordingTarget.WindowBounds(selection.Window);
                        var display=displays.FirstOrDefault(d=>d.Bounds.Left<=bounds.X+bounds.Width/2 && bounds.X+bounds.Width/2<d.Bounds.Right && d.Bounds.Top<=bounds.Y+bounds.Height/2 && bounds.Y+bounds.Height/2<d.Bounds.Bottom)??Native.PointerDisplay();
                        StartRecording(Recording.RecordingTarget.ForWindow(selection.Window),bounds,display);
                    } else {
                        var chosenRect=selection.Region!.Value;var area=new Capture.Core.PixelRect(chosenRect.X,chosenRect.Y,chosenRect.Width,chosenRect.Height);
                        var target=Recording.RecordingTarget.ForArea(area)??throw new InvalidOperationException("녹화할 영역이 화면 밖에 있습니다.");
                        var display=displays.First(d=>d.Handle==target.Handle);
                        StartRecording(target,new(display.Bounds.Left+target.Region.X,display.Bounds.Top+target.Region.Y,target.Region.Width,target.Region.Height),display);
                    }
                    return;
                }
                if(selection.Window!=0){result=await engine.CaptureWindowAsync(selection.Window,token);windowCapture=true;}
                else {
                    var rect=selection.Region!.Value;
                    var index=live?displays.ToList().FindIndex(d=>rect.X>=d.Bounds.Left && rect.Y>=d.Bounds.Top && rect.X+rect.Width<=d.Bounds.Right && rect.Y+rect.Height<=d.Bounds.Bottom):Array.FindIndex(shots,f=>Contains(f,rect));
                    if(index<0)throw new InvalidOperationException("선택 영역의 화면 구성이 바뀌었습니다. 다시 캡처해 주세요.");
                    CapturedFrame source;
                    if(live) {
                        // The overlay has just closed: give the app below a moment to repaint as active before the shot.
                        await Task.Delay(50,token);await Task.Run(()=>Native.DwmFlush(),token);
                        source=await engine.CaptureMonitorAsync(displays[index].Handle,token);diagnostics.Frames([source]);
                        if(!Contains(source,rect))throw new InvalidOperationException("선택 영역의 화면 구성이 바뀌었습니다. 다시 캡처해 주세요.");
                    } else source=shots[index];
                    result=Crop(source,rect);
                    if(command=="ocr"){_=InstantRecognizeAsync(result.Image);return;}
                    repeatRegion=rect;repeatMonitor=displays[index].Name;repeatMonitorBounds=displays[index].Bounds;
                    if(command=="scroll") {
                        var monitorName=displays[index].Name;
                        var monitorBounds=displays[index].Bounds;
                        scrollWindow=new ManualScrollWindow(result.Image,async cancel=>{
                            var current=Native.Displays().FirstOrDefault(d=>d.Name==monitorName)??throw new InvalidOperationException("캡처 중 모니터가 변경됐습니다.");
                            if(current.Bounds.Left!=monitorBounds.Left || current.Bounds.Top!=monitorBounds.Top || current.Bounds.Right!=monitorBounds.Right || current.Bounds.Bottom!=monitorBounds.Bottom)throw new InvalidOperationException("모니터 위치나 해상도가 바뀌었습니다. 스크롤 캡처를 다시 시작해 주세요.");
                            return Crop(await engine.CaptureMonitorAsync(current.Handle,cancel),rect).Image;
                        },(notches,horizontal)=>Native.WheelAt(rect.X+rect.Width/2,rect.Y+rect.Height/2,notches,horizontal));
                        Native.GetCursorPos(out var pointerBefore);
                        scrollWindow.Closed+=(_,_)=>Native.SetCursorPos(pointerBefore.X,pointerBefore.Y);
                        scrollWindow.Loaded+=(_,_)=>PlaceBeside(scrollWindow,rect,displays[index]);
                        scrollWindow.Finished+=image=>{Received(image,"수동 스크롤 캡처 · 겹침 검증 완료",true);Edit(image);};
                        scrollWindow.Closed+=(_,_)=>{hotkeys?.UnregisterScrollKeys();scrollWindow=null;};
                        scrollWindow.Show();
                        try{hotkeys?.RegisterScrollKeys();}catch(Exception error){scrollWindow.Message(error.Message);}
                        return;
                    }
                }
            } else if(command=="repeat") {
                if(repeatRegion is not Int32Rect rect)throw new InvalidOperationException("먼저 영역을 캡처해 주세요.");
                var display=Native.Displays().FirstOrDefault(d=>d.Name==repeatMonitor && rect.X>=d.Bounds.Left && rect.Y>=d.Bounds.Top && rect.X+rect.Width<=d.Bounds.Right && rect.Y+rect.Height<=d.Bounds.Bottom)??throw new InvalidOperationException("이전 영역의 화면 구성이 바뀌었습니다. 영역을 다시 선택해 주세요.");
                if(repeatMonitorBounds is not Native.RECT oldBounds || oldBounds.Left!=display.Bounds.Left || oldBounds.Top!=display.Bounds.Top || oldBounds.Right!=display.Bounds.Right || oldBounds.Bottom!=display.Bounds.Bottom)throw new InvalidOperationException("이전 영역의 모니터 위치나 해상도가 바뀌었습니다. 영역을 다시 선택해 주세요.");
                result=Crop(await engine.CaptureMonitorAsync(display.Handle,token),rect);
            } else if(command=="desktop")result=await engine.CaptureDesktopAsync(token);
            else result=await engine.CaptureMonitorAsync(Native.PointerDisplay().Handle,token);
            if(command is not ("region" or "pick-window" or "scroll" or "ocr")) {diagnostics.Frames([result]);diagnostics.Complete("snapshot-ready");}
            if(command=="delayed")cursor=settings.IncludeCursor?CursorSnapshot.Capture():null;
            if(cursor!=null)result=cursor.DrawOnto(result);
            if(windowCapture && settings.WindowStyle!=WindowCaptureStyle.Plain) {
                var frame=WindowBackdrop(settings.WindowStyle);var framed=BackdropRenderer.Compose(result.Image,frame);
                framedWindows.AddOrUpdate(framed,new(result.Image,frame));result=result with{Image=framed};
            }
            if(destination!=null)destination.AddCapturedImage(result.Image);
            else Received(result.Image,$"{result.Engine} · {result.Image.PixelWidth} × {result.Image.PixelHeight} px · 처리 {clock.ElapsedMilliseconds}ms (선택 시간 포함)");
        } catch(OperationCanceledException) {diagnostics.Complete("cancelled");status.Text="캡처를 취소했습니다.";}
        catch(Exception error){diagnostics.Complete("error:"+error.GetType().Name);Error(error);}
        finally {
            diagnostics.Complete("finished-before-overlay-render");
            activeCapture.Dispose();activeCapture=null;capturing=false;
            foreach(var window in hidden) {
                if(window is PreviewWindow p){if(previews.Contains(p))p.Show();}
                else if(Windows.Cast<Window>().Contains(window)) {var activate=window.ShowActivated;window.ShowActivated=false;window.Show();window.ShowActivated=activate;}
            }
            if(destination!=null && !quitting && Windows.Cast<Window>().Contains(destination))destination.ShowDocument();
            // Another mode was chosen on the all-in-one bar; run it now that this capture has fully finished.
            if(nextCommand!=null)_=RunCommandAsync(nextCommand,null,destination);
        }
    }
    private bool quitAfterRecording;
    /// <summary>Starts a recording with the current settings; the popup appears when it is saved.</summary>
    private async void StartRecording(Recording.RecordingTarget target,Capture.Core.PixelRect desktop,DisplayInfo display) {
        var controller=new Recording.RecordingController(target,desktop,display,new(settings.SaveFolder,()=>Capture.Core.FileNameTemplate.Render(settings.FileNameTemplate,DateTime.Now,Guid.NewGuid().ToString("N")[..4]),settings.RecordFps,settings.RecordCursor,settings.RecordCountdown?3:0,settings.RecordSystemAudio,settings.RecordMicrophone,TimeSpan.FromSeconds(settings.RecordSketchFadeSeconds)));
        controller.Progress+=elapsed=>tray?.SetTip(elapsed is TimeSpan t?$"Snaplet · 녹화 중 {Capture.Core.RecordingControls.Clock(t)}":"Snaplet · 빠른 캡처");
        try {
            var result=await controller.RunAsync();
            if(result is null){status.Text="녹화를 취소했습니다.";return;}
            status.Text=$"녹화 저장: {Path.GetFileName(result.Path)}"+(result.EndedBecause is string why?$" · {why} 녹화를 마쳤습니다":"")+(result.SoundProblems is {Count:>0} problems?" · "+string.Join(" ",problems):"");
            if(settings.CopyAfterCapture)Recording.RecordingPopup.CopyFile(result.Path);
            if(quitAfterRecording){Shutdown();return;}
            if(settings.AfterCapture==AfterCaptureAction.None)return;
            var popup=new Recording.RecordingPopup(result,()=>EditRecording(result.Path,result.HasSound));
            popup.Loaded+=(_,_)=>{Native.GetCursorPos(out var at);var work=Native.PointerDisplay().Work;Recording.RecordingLook.PlacePhysical(popup,(w,h)=>PreviewWindow.PopupPlacement(at.X,at.Y,w,h,work.Left,work.Top,work.Right,work.Bottom));};
            popup.Show();
        } catch(Exception error){Error(error);if(quitAfterRecording)Shutdown();}
    }
    /// <summary>Trim, mute, resize, GIF and frame-to-image for a saved recording.</summary>
    private void EditRecording(string path,bool hasSound) {
        var window=new Recording.RecordingEditWindow(path,hasSound,image=>{Received(image,"녹화 장면",true);Edit(image);});
        window.Show();window.Activate();
    }
    private Task<SelectionResult?> SelectAsync(IReadOnlyList<DisplayInfo> displays,CapturedFrame[] shots,IReadOnlyList<PickableWindow>? targets,CancellationToken token,CaptureDiagnostics diagnostics,SelectionOptions options) {
        var completion=new TaskCompletionSource<SelectionResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var overlays=new List<SelectionWindow>();
        bool completed=false;int rendered=0;
        diagnostics.Mark("overlayCreateStartedMs");
        void Finish(SelectionResult? result) {
            if(completed)return;completed=true;
            foreach(var overlay in overlays)overlay.Close();completion.TrySetResult(result);
        }
        for(var i=0;i<displays.Count;i++) {
            var overlay=new SelectionWindow(displays[i],i<shots.Length?shots[i].Image:null,targets,options);overlays.Add(overlay);overlay.Completed+=Finish;
            overlay.SelectionStarted+=()=>{foreach(var other in overlays)if(other!=overlay)other.ClearSelection();};
            overlay.Closed+=(_,_)=>{if(!completed)Finish(null);};
            overlay.ContentRendered+=(_,_)=>{if(++rendered==displays.Count){diagnostics.Mark("overlayContentRenderedMs");diagnostics.Complete("overlay-rendered");}};
        }
        try {
            foreach(var overlay in overlays)overlay.Show();
            diagnostics.Mark("overlaysShownMs");
            var pointer=Native.PointerDisplay();var index=displays.ToList().FindIndex(d=>d.Handle==pointer.Handle);
            if(index<0)throw new InvalidOperationException("화면 구성이 변경됐습니다. 다시 캡처해 주세요.");
            overlays[index].Activate();
        } catch {Finish(null);throw;}
        var registration=token.Register(()=>Dispatcher.BeginInvoke(()=>Finish(null)));
        _=completion.Task.ContinueWith(_=>registration.Dispose(),TaskScheduler.Default);
        return completion.Task;
    }
    /// <summary>Window framing presets; the editor opens the bare window with this as its backdrop, so it can be changed or turned off.</summary>
    internal static Capture.Core.Backdrop WindowBackdrop(WindowCaptureStyle style)=>style==WindowCaptureStyle.Shadow
        ?new(Enabled:true,Fill:Capture.Core.BackdropFill.Transparent,Padding:36,CornerRadius:8,Shadow:.7)
        :new(Enabled:true,Fill:Capture.Core.BackdropFill.Gradient,Preset:4,Padding:56,CornerRadius:8,Shadow:.6);
    /// <summary>Keeps the scroll panel off the captured area so automatic wheel input never lands on Snaplet itself.</summary>
    private static void PlaceBeside(Window window,Int32Rect region,DisplayInfo display)
    {
        var hwnd=new WindowInteropHelper(window).Handle;if(hwnd==0 || !Native.GetWindowRect(hwnd,out var r))return;
        var work=display.Work;int w=r.Width,h=r.Height;
        int x=region.X+region.Width+16<=work.Right-w?region.X+region.Width+16:region.X-16-w>=work.Left?region.X-16-w:work.Right-w-16;
        int y=Math.Clamp(region.Y,work.Top,Math.Max(work.Top,work.Bottom-h));
        Native.SetWindowPos(hwnd,(nint)(-1),x,y,0,0,0x1|0x10);
    }
    private static bool Contains(CapturedFrame f,Int32Rect r)=>r.X>=f.X && r.Y>=f.Y && r.X+r.Width<=f.X+f.Image.PixelWidth && r.Y+r.Height<=f.Y+f.Image.PixelHeight;
    private static CapturedFrame Crop(CapturedFrame source,Int32Rect r) {
        if(!Contains(source,r))throw new InvalidOperationException("선택 영역이 캡처 화면을 벗어났습니다.");
        var image=new CroppedBitmap(source.Image,new Int32Rect(r.X-source.X,r.Y-source.Y,r.Width,r.Height));image.Freeze();return new(image,r.X,r.Y,source.Engine) {CaptureMilliseconds=source.CaptureMilliseconds,FallbackReason=source.FallbackReason};
    }
    /// <param name="openingEditor">The caller opens the editor itself (scroll capture), so the Editor setting must not open it again.</param>
    private void Received(BitmapSource image,string detail,bool openingEditor=false) {
        var revision=++captureRevision;
        var copyLease=settings.CopyAfterCapture?ImageActions.ReserveClipboard():0;
        history.Insert(0,image);historyRecords.GetOrCreateValue(image).When=DateTime.Now;
        while(history.Count>1 && (history.Count>12 || history.Sum(x=>(long)x.PixelWidth*x.PixelHeight*4)>256_000_000))history.RemoveAt(history.Count-1);
        home?.UpdateRecent(history);gallery?.Reload();status.Text=detail;
        if(settings.AfterCapture==AfterCaptureAction.Popup)ShowPopup(image);
        else if(settings.AfterCapture==AfterCaptureAction.Editor && !openingEditor)Edit(image);
        _=AfterCaptureAsync(image,settings,revision,copyLease);
        if(settings.KeepHistoryOnDisk)_=Task.Run(()=>{try{WriteHistoryFile(image);Dispatcher.BeginInvoke(()=>gallery?.Reload());}catch(Exception error) when(error is IOException or UnauthorizedAccessException){}});
    }
    private void WriteHistoryFile(BitmapSource image)=>historyRecords.GetOrCreateValue(image).Path=HistoryStore.Save(image);
    /// <summary>The disk history when it is on, plus anything in memory that has no file (yet). A capture is never listed twice.</summary>
    private IReadOnlyList<GalleryItem> GalleryItems() {
        var items=new List<GalleryItem>();
        if(settings.KeepHistoryOnDisk)foreach(var (path,when) in HistoryStore.Entries())items.Add(new(when,path,null));
        foreach(var image in history) {
            var record=historyRecords.GetOrCreateValue(image);
            if(!settings.KeepHistoryOnDisk || record.Path is null || !items.Any(i=>i.Path==record.Path))items.Add(new(record.When,null,image));
        }
        return items;
    }
    private void DeleteCapture(GalleryItem item) {
        if(item.Path!=null)HistoryStore.Delete(item.Path);
        history.RemoveAll(image=>ReferenceEquals(image,item.Memory) || (item.Path!=null && historyRecords.GetOrCreateValue(image).Path==item.Path));
        home?.UpdateRecent(history);gallery?.Reload();
    }
    private void ClearCaptures() {
        if(!UI.NoticeWindow.Confirm(gallery,"캡처 기록을 모두 지울까요?","되돌릴 수 없습니다. 저장 폴더에 저장한 파일은 지워지지 않습니다.","모두 지우기"))return;
        HistoryStore.Clear();history.Clear();closedPopups.Clear();
        home?.UpdateRecent(history);gallery?.Reload();
    }
    private void ShowGallery() {
        if(gallery is not null){gallery.Reload();gallery.Show();gallery.Activate();return;}
        gallery=new GalleryWindow(GalleryItems,Edit,DeleteCapture,ClearCaptures,()=>ShowSettingsPage("storage"),()=>settings.KeepHistoryOnDisk);
        gallery.Closed+=(_,_)=>gallery=null;
        Exclude(gallery);gallery.Show();gallery.Activate();
    }
    /// <summary>Popups stack up to a limit; the most recently closed ones can be brought back from the tray.</summary>
    private const int PopupLimit=5;
    private readonly List<BitmapSource> closedPopups=[];
    private void ShowPopup(BitmapSource image)
    {
        var open=previews.Where(p=>!p.Pinned).ToArray();
        foreach(var old in open.Take(Math.Max(0,open.Length-PopupLimit+1)))old.Close();
        var preview=new PreviewWindow(image,settings,nearPointer:true);previews.Add(preview);
        preview.Occupied=()=>previews.Where(p=>p!=preview && !p.Pinned).Select(p=>p.ScreenBounds).Where(b=>b.Right>b.Left).ToArray();
        preview.EditRequested+=Edit;preview.OcrRequested+=source=>_=RecognizeAsync(source);
        preview.CloseAllRequested+=()=>{foreach(var p in previews.Where(p=>!p.Pinned).ToArray())p.Close();};
        preview.Closed+=(_,_)=>{
            previews.Remove(preview);if(preview.Pinned || preview.HandedOff)return;
            closedPopups.Insert(0,preview.Image);if(closedPopups.Count>PopupLimit)closedPopups.RemoveAt(closedPopups.Count-1);
        };
        preview.Show();
    }
    private async Task AfterCaptureAsync(BitmapSource image,AppSettings snapshot,long revision,long copyLease) {
        backgroundExports++;
        try {
            // Let the preview paint before encoding and clipboard work.
            await Dispatcher.InvokeAsync(()=>{},DispatcherPriority.Background);
            if(snapshot.CopyAfterCapture && revision==captureRevision)await ImageActions.CopyAsync(image,()=>revision==captureRevision,copyLease);
            if(snapshot.SaveAfterCapture){Directory.CreateDirectory(snapshot.SaveFolder);var path=Path.Combine(snapshot.SaveFolder,ImageActions.DefaultName());await Task.Run(()=>ImageActions.Save(image,path));}
        } catch(Exception error){Error(error);}
        finally {backgroundExports--;}
    }
    private void Edit(BitmapSource image)=>Edit(image,null);
    /// <summary>Opens an image or a ".snaplet" project in a new editor.</summary>
    private void OpenPath(string path) {
        if(ProjectFileIO.IsProject(path)){var (image,document)=ProjectFileIO.Load(path);Edit(image,document);if(editors.TryGetValue(image,out var opened))opened.ProjectPath=path;}
        else Edit(ImageActions.Load(path));
    }
    private void Edit(BitmapSource image,Capture.Core.EditableDocument? document) {
        // The editor opens on the monitor under the pointer: the one the capture or its preview was on, not the primary one.
        Native.POINT? pointer=Native.GetCursorPos(out var at)?at:null;
        if(editors.TryGetValue(image,out var existing)){existing.OpenAt=pointer;existing.ShowDocument();return;}
        // Release older hidden documents; visible editors are owned by the user.
        foreach(var pair in editors.Where(p=>!p.Value.IsVisible).ToArray()) {
            if(editors.Count<12 && editors.Values.Sum(window=>window.EstimatedImageBytes)<256_000_000)break;
            pair.Value.CloseForExit();editors.Remove(pair.Key);
        }
        // A framed window opens as the bare window with its frame as an editable backdrop.
        var opened=image;
        if(document is null && framedWindows.TryGetValue(image,out var framed)) {
            opened=framed.Window;var w=opened.PixelWidth;var h=opened.PixelHeight;
            document=Capture.Core.EditableDocument.Restore(w,h,new(0,0,w,h),new(0,0,w,h),[],1,framed.Backdrop,1);
        }
        var window=new EditorWindow(opened,document){EscapeAction=settings.EscapeAction,EscapeSaveFolder=settings.SaveFolder,OpenAt=pointer};editors[image]=window;
        window.OcrRequested+=source=>_=RecognizeAsync(source);window.RasterizedRequested+=Edit;
        window.AddCaptureRequested+=()=>RunCommandAsync("region",null,window);
        window.PinRequested+=bitmap=>{
            var pin=new PreviewWindow(bitmap,settings,true);previews.Add(pin);pin.EditRequested+=Edit;pin.OcrRequested+=source=>_=RecognizeAsync(source);
            pin.Closed+=(_,_)=>previews.Remove(pin);pin.Show();
        };
        window.Closed+=(_,_)=>editors.Remove(image);Exclude(window);
        // An image opened from the empty main window takes its place, so the window appears to fill in.
        // Closing it brings the main window back where the editor was, instead of leaving only the tray.
        if(home is {IsVisible:true,WindowState:not WindowState.Minimized}) {
            window.OpenAt=null;window.WindowStartupLocation=WindowStartupLocation.Manual;window.Left=home.Left;window.Top=home.Top;window.Width=home.Width;window.Height=home.Height;window.WindowState=home.WindowState;home.Hide();
            window.Closing+=(_,_)=>{
                if(quitting || home is null || home.IsVisible || editors.Values.Any(e=>e!=window && e.IsVisible))return;
                if(window.WindowState==WindowState.Normal){home.Left=window.Left;home.Top=window.Top;home.Width=window.Width;home.Height=window.Height;}
                home.WindowState=window.WindowState==WindowState.Maximized?WindowState.Maximized:WindowState.Normal;home.Show();
            };
        }
        // Unpinned popups would float over the editor; they can be brought back from the tray.
        foreach(var popup in previews.Where(p=>!p.Pinned).ToArray())popup.Close();
        window.ShowDocument();
    }
    /// <summary>OCR button in preview/editor: decoded QR codes first, then recognised text.</summary>
    private async Task RecognizeAsync(BitmapSource image) {
        try {
            status.Text="텍스트와 QR 코드를 읽는 중…";
            var codes=await Task.Run(()=>QrReader.Decode(image));
            var text=JoinIfWanted(await TesseractOcr.RecognizeAsync(image,CancellationToken.None));
            var combined=string.Join("\n\n",codes.Concat(string.IsNullOrWhiteSpace(text)?Array.Empty<string>():new[]{text}));
            var window=new OcrWindow(combined,codes.Count>0?$"QR 코드 {codes.Count}개를 읽었습니다.":null);Exclude(window);window.Show();window.Activate();status.Text="텍스트 추출을 완료했습니다.";
        } catch(Exception error){Error(error);}
    }
    /// <summary>
    /// Instant recognition hotkey: a QR/2D code wins (its exact payload is copied); otherwise OCR text is copied.
    /// The result window opens for review, already copied, like the original's "Instant Text/QR Recognition".
    /// </summary>
    private async Task InstantRecognizeAsync(BitmapSource image) {
        try {
            status.Text="텍스트와 QR 코드를 읽는 중…";
            var codes=await Task.Run(()=>QrReader.Decode(image));
            string text;string notice;
            if(codes.Count>0){text=string.Join("\n",codes);notice=codes.Count==1?"QR 코드 내용을 클립보드에 복사했습니다.":$"QR 코드 {codes.Count}개를 클립보드에 복사했습니다.";}
            else {text=JoinIfWanted(await TesseractOcr.RecognizeAsync(image,CancellationToken.None)).Trim();notice=text.Length>0?"인식한 텍스트를 클립보드에 복사했습니다.":"인식된 텍스트가 없습니다.";}
            if(text.Length>0){try{Clipboard.SetText(text);}catch(ExternalException){notice="다른 앱이 클립보드를 사용 중이라 복사하지 못했습니다. 아래에서 복사하세요.";}}
            status.Text=notice;
            var window=new OcrWindow(text,notice);Exclude(window);window.Show();window.Activate();
        } catch(Exception error){Error(error);}
    }
    private string JoinIfWanted(string text)=>settings.OcrJoinLines?System.Text.RegularExpressions.Regex.Replace(text.Trim(),@"\s*\r?\n\s*"," "):text;
    private void OpenImage() {
        var dialog=new OpenFileDialog {Filter=$"이미지와 프로젝트|{ImageActions.ImagePattern};*{Capture.Core.ProjectFile.Extension}|이미지|{ImageActions.ImagePattern}|"+ProjectFileIO.DialogFilter};
        if(dialog.ShowDialog()!=true)return;
        try{OpenPath(dialog.FileName);}catch(Exception error){Error(error);}
    }
    private void ClipboardImage() {try{if(Clipboard.GetImage() is BitmapSource image){image.Freeze();Edit(image);}else status.Text="클립보드에 이미지가 없습니다.";}catch(Exception error){Error(error);}}
    private void ShowSettings()=>ShowSettingsPage("capture");
    private void ShowSettingsPage(string page) {
        if(preferences is not null){preferences.SelectPage(page);preferences.Show();preferences.Activate();return;}
        preferences=new SettingsWindow(settings,next=>{
            var previous=settings;
            if(previous.KeepHistoryOnDisk && !next.KeepHistoryOnDisk)HistoryStore.Clear();
            if(previous.EnableDeepLinks!=next.EnableDeepLinks)CommandChannel.SetProtocolRegistration(next.EnableDeepLinks);
            if(previous.LaunchAtLogin!=next.LaunchAtLogin && !StartupRegistration.Apply(next.LaunchAtLogin))throw new InvalidOperationException("로그인 시 자동 실행을 설정하지 못했습니다. Windows 설정 → 앱 → 시작 프로그램을 확인해 주세요.");
            if(!previous.KeepHistoryOnDisk && next.KeepHistoryOnDisk){var oldestFirst=history.AsEnumerable().Reverse().ToArray();_=Task.Run(()=>{foreach(var image in oldestFirst){try{WriteHistoryFile(image);Thread.Sleep(2);}catch(Exception error) when(error is IOException or UnauthorizedAccessException){}}});}
            hotkeys?.Apply(next.Hotkeys);
            if(previous.LiveSelection!=next.LiveSelection)liveOverride=null;
            try{SettingsStore.Save(next);settings=next;ImageActions.NameTemplate=next.FileNameTemplate;Editor.TextFonts.DefaultName=next.DefaultTextFont;}catch{hotkeys?.Apply(previous.Hotkeys);throw;}
            foreach(var editor in editors.Values){editor.EscapeAction=settings.EscapeAction;editor.EscapeSaveFolder=settings.SaveFolder;}
            home?.UpdateSettings(settings);gallery?.Reload();status.Text="설정을 저장했습니다.";
        },updates,RestartForUpdate);preferences.SelectPage(page);preferences.Closed+=(_,_)=>preferences=null;Exclude(preferences);preferences.Show();
    }
    private async Task CheckUpdatesAfterStartupAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(15));
        if(!quitting && settings.AutoUpdate && updates!=null)await updates.CheckAsync(true);
    }
    private void RestartForUpdate()
    {
        if(updates?.Snapshot.Stage!=UpdateStage.Ready)return;
        if(capturing || scrollWindow!=null || backgroundExports>0 || Recording.RecordingController.Active!=null || editors.Values.Any(editor=>editor.IsExporting)){UI.NoticeWindow.Alert(preferences,"현재 작업을 먼저 마쳐 주세요","진행 중인 캡처·복사·저장을 완료한 뒤 업데이트할 수 있습니다.");return;}
        if((history.Count>0 || editors.Count>0) && !UI.NoticeWindow.Confirm(preferences,"업데이트하고 다시 시작할까요?","최근 캡처와 저장하지 않은 편집은 다시 시작하면 사라집니다. 필요한 이미지를 먼저 복사하거나 저장하세요.","업데이트하고 다시 시작"))return;
        if(capturing || scrollWindow!=null || backgroundExports>0 || editors.Values.Any(editor=>editor.IsExporting))return;
        updates.ApplyAndRestart(()=>{quitting=true;foreach(var editor in editors.Values.ToArray())editor.CloseForExit();Shutdown();});
    }
    /// <summary>
    /// The tray menu keeps only what is reached for from the tray: one entry for the capture toolbar (every capture and
    /// recording mode lives there), the closed popup, recent captures, the clipboard image and opening a file.
    /// </summary>
    private void ShowTrayMenu() {
        var menu=Editor.EditorTheme.Themed(new ContextMenu {Placement=PlacementMode.MousePoint},Editor.EditorTheme.SystemUsesDark());
        MenuItem Item(string text,string glyph,Action? action){var item=new MenuItem {Header=text,Icon=UI.Ui.Icon(glyph,16),IsEnabled=action is not null};if(action is not null)item.Click+=(_,_)=>action();return item;}
        void Add(string text,string glyph,Action? action)=>menu.Items.Add(Item(text,glyph,action));
        if(Recording.RecordingController.Active is {} recording) {
            Add($"녹화 정지하고 저장 ({Capture.Core.RecordingControls.Clock(recording.Elapsed)})","stop",recording.Stop);
            Add(recording.Paused?"이어서 녹화":"녹화 일시정지",recording.Paused?"play":"pause",recording.TogglePause);
            menu.Items.Add(new Separator());
        }
        var toolbarItem=Item("캡처 도구 모음 열기","region",()=>_=RunCommandAsync("toolbar"));
        if(settings.Hotkeys.FirstOrDefault(k=>k.Command=="toolbar") is {Assigned:true} toolbarKey)toolbarItem.InputGestureText=toolbarKey.ToString();
        menu.Items.Add(toolbarItem);
        // The main window is not one click away when the left click opens the toolbar, so the menu offers it.
        Add("Snaplet 열기","image",ShowHome);
        menu.Items.Add(new Separator());
        // Always listed, greyed out when there is nothing to bring back, so the menu keeps its shape.
        Add("닫은 캡처 팝업 다시 열기","undo",closedPopups.Count>0?()=>{if(closedPopups.Count==0)return;var image=closedPopups[0];closedPopups.RemoveAt(0);ShowPopup(image);}:null);
        var recent=Item(settings.KeepHistoryOnDisk?"최근 캡처":"최근 캡처 (메모리)","history",null);recent.IsEnabled=true;
        foreach(var image in history){var bitmap=image;var item=new MenuItem {Header=UI.Ui.Thumbnail(bitmap,$"{bitmap.PixelWidth} × {bitmap.PixelHeight} px")};item.Click+=(_,_)=>Edit(bitmap);recent.Items.Add(item);}
        if(history.Count==0)recent.Items.Add(new MenuItem {Header="아직 캡처가 없습니다",IsEnabled=false});
        recent.Items.Add(new Separator());recent.Items.Add(Item("캡처 기록 모두 보기…","image",ShowGallery));
        menu.Items.Add(recent);
        Add("클립보드 이미지 편집","clipboard",ClipboardImage);
        Add("이미지 열기…","folder",OpenImage);
        if(previews.Any(p=>p.Pinned)) {
            menu.Items.Add(new Separator());
            if(previews.Any(p=>p.ClickThrough))Add("고정 이미지 클릭 통과 해제","select",()=>{foreach(var p in previews)p.SetClickThrough(false);});
            Add("고정 이미지 모두 닫기","pin",()=>{foreach(var p in previews.Where(p=>p.Pinned).ToArray())p.Close();});
        }
        menu.Items.Add(new Separator());
        Add("설정…","settings",ShowSettings);
        Add("Snaplet 종료","close",()=>{if(Recording.RecordingController.Active is {} running){quitAfterRecording=true;running.Stop();}else Shutdown();});
        menu.IsOpen=true;
    }
    private CaptureToolbar? captureToolbar;
    /// <summary>Opens the capture toolbar on the pointer's screen, or brings back the one already open.</summary>
    private void ShowCaptureToolbar() {
        if(captureToolbar is not null){captureToolbar.Activate();return;}
        // After the tray menu has closed, so the toolbar takes focus instead of losing it to the closing menu.
        _=Dispatcher.InvokeAsync(()=>{
            if(captureToolbar is not null || quitting)return;
            captureToolbar=new CaptureToolbar(command=>_=RunCommandAsync(command),Recording.RecordingController.Active is not null);
            captureToolbar.Closed+=(_,_)=>captureToolbar=null;
            captureToolbar.Show();captureToolbar.Activate();
        },DispatcherPriority.Background);
    }
    private void ShowTrayNotice() {
        if(tray is null)return;
        var toolbar=settings.Hotkeys.FirstOrDefault(k=>k.Command=="toolbar");
        var click=settings.IconAction==IconAction.Toolbar?"아이콘 클릭으로 캡처 도구 모음":"아이콘 클릭으로 열기";
        tray.Notify("Snaplet이 트레이에서 실행 중입니다",(toolbar is {Assigned:true}?$"{toolbar} 캡처 도구 모음 · ":"")+click+", 오른쪽 클릭으로 메뉴");
        try{var next=settings with{TrayNoticeShown=true};SettingsStore.Save(next);settings=next;}catch(Exception error) when(error is IOException or UnauthorizedAccessException){}
    }
    /// <summary>The taskbar pin, a second launch and the tray icon's left click: the capture toolbar, or the main window if chosen.</summary>
    private void OpenFromIcon() {
        if(quitting)return;
        if(settings.IconAction==IconAction.Home)ShowHome();else ShowCaptureToolbar();
    }
    private void ShowHome() {
        if(home is not null){home.UpdateSettings(settings);home.UpdateRecent(history);home.Show();home.Activate();return;}
        home=new HomeWindow(settings,command=>_=RunCommandAsync(command),OpenImage,ClipboardImage,()=>Edit(ImageActions.Demo()),ShowSettings,Edit,OpenPath,status);
        home.UpdateRecent(history);
        home.Closing+=(_,e)=>{if(!quitting){e.Cancel=true;home.Hide();}};
        Exclude(home);home.Show();home.Activate();
    }
    private static void Exclude(Window window) {window.SourceInitialized+=(_,_)=>Native.SetWindowDisplayAffinity(new WindowInteropHelper(window).Handle,0x11);}
    private void Error(Exception error) {status.Text=error.Message;UI.NoticeWindow.Alert(home,"작업을 완료하지 못했습니다",error.Message);}
    private async void RunSelfTests(string[] args) {
        var index=Array.IndexOf(args,"--self-test");var path=index+1<args.Length?args[index+1]:Path.Combine(Environment.CurrentDirectory,"smoke-results");
        try {
            Directory.CreateDirectory(path);
            System.Windows.Media.RenderOptions.ProcessRenderMode=RenderMode.SoftwareOnly;
            EditorSmokeTest.Run(path);
            UI.UiSmokeTest.Run(path);
            UI.SelectionSmokeTest.Run(path);
            await UI.GallerySmokeTest.RunAsync(path);
            UI.ProjectSmokeTest.Run(path);
            UI.ImportSmokeTest.Run(path);
            BackdropSmokeTest.Run(path);
            await UI.ScrollSmokeTest.RunAsync(path);
            File.WriteAllText(Path.Combine(path,"recording-synthetic.txt"),await Recording.RecordingProbe.SyntheticAsync(path));
            File.WriteAllText(Path.Combine(path,"recording-smoke.txt"),await Recording.RecordingSmokeTest.RunAsync(path));
            File.WriteAllText(Path.Combine(path,"recording-flow.txt"),await Recording.RecordingSmokeTest.RunFlowAsync(path));
            File.WriteAllText(Path.Combine(path,"recording-sound.txt"),await Recording.RecordingSmokeTest.RunSoundAsync(path));
            File.WriteAllText(Path.Combine(path,"recording-sketch.txt"),await Recording.RecordingSmokeTest.RunSketchAsync(path));
            File.WriteAllText(Path.Combine(path,"recording-edit.txt"),await Recording.RecordingSmokeTest.RunEditAsync(path));
            File.WriteAllText(Path.Combine(path,"recording-recovery.txt"),Recording.RecordingSmokeTest.RunRecovery(path));
            FidelitySheet.Run(path);
            await UpdateSmokeTest.RunAsync(path);
            GdiSnapshot.RunSelfTest();
            File.WriteAllText(Path.Combine(path,"gdi-smoke.txt"),"PASS: synthetic 2x2 DIB→BitBlt pixel order, opaque alpha, native resource lifetime and pre-cancellation. No desktop capture.");
            if(args.Contains("--ocr-test")) {
                var visual=new DrawingVisual();using(var dc=visual.RenderOpen()) {
                    dc.DrawRectangle(Brushes.White,null,new Rect(0,0,1100,180));
                    dc.DrawText(new FormattedText("CAPTURE OCR 12345",System.Globalization.CultureInfo.InvariantCulture,FlowDirection.LeftToRight,new Typeface("Arial"),65,Brushes.Black,1),new Point(30,45));
                }
                var fixture=new RenderTargetBitmap(1100,180,96,96,PixelFormats.Pbgra32);fixture.Render(visual);fixture.Freeze();
                var text=await TesseractOcr.RecognizeAsync(fixture);File.WriteAllText(Path.Combine(path,"ocr-result.txt"),text);
                var textRegions=await TesseractOcr.FindTextRegionsAsync(fixture);
                if(textRegions.Count<3 || textRegions.Any(r=>r.X<0 || r.Y<0 || r.Right>fixture.PixelWidth || r.Bottom>fixture.PixelHeight))throw new InvalidOperationException("텍스트 영역 OCR 검증 실패");
                File.WriteAllText(Path.Combine(path,"ocr-text-regions.txt"),$"PASS: {textRegions.Count} recognized word regions within fixture bounds.");
                var normalized=new string(text.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
                if(!normalized.Contains("CAPTUREOCR12345"))throw new InvalidOperationException("OCR smoke fixture mismatch: "+text);
            }
            File.WriteAllText(Path.Combine(path,"result.txt"),"PASS: renderer/model and synthetic GDI smoke tests. Real desktop capture/hotkeys/focus were not tested.");Shutdown(0);
        } catch(Exception error){Directory.CreateDirectory(path);File.WriteAllText(Path.Combine(path,"result.txt"),error.ToString());Shutdown(1);}
    }
    private static void CleanDragFiles() {
        try {var folder=Path.Combine(SettingsStore.DirectoryPath,"Drag");if(Directory.Exists(folder))foreach(var path in Directory.GetFiles(folder,"*.png"))if(File.GetLastWriteTimeUtc(path)<DateTime.UtcNow.AddDays(-1))File.Delete(path);}catch(IOException){}catch(UnauthorizedAccessException){}
    }
    protected override void OnExit(ExitEventArgs e) {
        quitting=true;commandListener.Cancel();updates?.Dispose();updatePoll.Stop();activeCapture?.Cancel();wakeRegistration?.Unregister(null);wake?.Dispose();tray?.Dispose();hotkeys?.Dispose();singleton?.Dispose();base.OnExit(e);
    }
}
