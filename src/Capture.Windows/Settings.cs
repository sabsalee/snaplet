using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Input;
using Capture.Windows.Platform;

namespace Capture.Windows;

/// <summary>What Esc does when it closes an editor, matching the original's "action when hiding with Esc".</summary>
public enum EscapeAction { None, Copy, Save }

/// <summary>How window captures are framed: as captured, with a transparent margin and soft shadow, or on a gradient backdrop.</summary>
public enum WindowCaptureStyle { Plain, Shadow, Backdrop }

/// <summary>What opens when the Snaplet icon is clicked: on the taskbar, a second launch, or the tray icon's left click.</summary>
public enum IconAction { Toolbar, Home }

/// <summary>What appears once a capture is ready: a small action popup beside the pointer, the editor, or nothing.</summary>
public enum AfterCaptureAction { Popup, Editor, None }

public sealed record AppSettings
{
    /// <summary>Bumped whenever stored fields change meaning. Older files are migrated in <see cref="SettingsStore.Normalize"/>.</summary>
    public const int CurrentSchema = 4;
    public int SchemaVersion {get;init;}=CurrentSchema;
    public bool AutoUpdate {get;init;}=true;
    public bool CopyAfterCapture {get;init;}=true;
    public bool SaveAfterCapture {get;init;}
    public AfterCaptureAction AfterCapture {get;init;}=AfterCaptureAction.Popup;
    /// <summary>Schema 2 and earlier: the on/off preview switch. Read only to migrate into <see cref="AfterCapture"/>.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public bool? ShowPreview {get;init;}
    public bool ClosePreviewOutside {get;init;}=true;
    /// <summary>Keep the drawn area adjustable (handles, arrow keys, smart fit) until Enter instead of capturing on mouse release.</summary>
    public bool AdjustSelectionBeforeCapture {get;init;}
    public bool ShowCaptureModeBar {get;init;}
    /// <summary>Keep the screen moving during area selection and capture at the moment of choosing, instead of freezing it first.</summary>
    public bool LiveSelection {get;init;}
    /// <summary>Show the pixel loupe and crosshair in the selection overlay.</summary>
    public bool ShowLoupe {get;init;}=true;
    /// <summary>Join recognised lines with spaces before copying text.</summary>
    public bool OcrJoinLines {get;init;}
    public EscapeAction EscapeAction {get;init;}=EscapeAction.None;
    /// <summary>Composite the mouse pointer (as it was when the capture started) into the image.</summary>
    public bool IncludeCursor {get;init;}
    /// <summary>Keep the last 12 capture originals on disk so they survive restarts and updates.</summary>
    public bool KeepHistoryOnDisk {get;init;}
    /// <summary>Register the per-user snaplet:// protocol so links and launchers can trigger commands. Off by default.</summary>
    public bool EnableDeepLinks {get;init;}
    /// <summary>Start Snaplet in the tray when the user signs in to Windows (HKCU Run key).</summary>
    public bool LaunchAtLogin {get;init;}
    /// <summary>The one-time "Snaplet keeps running in the tray" notification has been shown.</summary>
    public bool TrayNoticeShown {get;init;}
    /// <summary>Clicking the pinned taskbar icon, launching again or left-clicking the tray icon opens this. Capture toolbar by default.</summary>
    public IconAction IconAction {get;init;}=IconAction.Toolbar;
    public WindowCaptureStyle WindowStyle {get;init;}=WindowCaptureStyle.Plain;
    public string SaveFolder {get;init;}=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),"Snaplet");
    /// <summary>File name template for saved images; see <see cref="Capture.Core.FileNameTemplate"/>.</summary>
    /// <summary>Default font of the text tool; blank uses Noto Sans KR when installed.</summary>
    public string DefaultTextFont {get;init;}="";
    /// <summary>Colours saved from the editor's colour popup, as #AARRGGBB.</summary>
    public List<string> SavedColors {get;init;}=[];
    public List<Capture.Core.Backdrop> SavedBackdrops {get;init;}=[];
    public string FileNameTemplate {get;init;}=Capture.Core.FileNameTemplate.Default;
    public List<HotkeyBinding> Hotkeys {get;init;}=DefaultHotkeys();
    /// <summary>Screen recording frame rate: 30 or 60.</summary>
    public int RecordFps {get;init;}=30;
    /// <summary>Show the mouse pointer in recordings.</summary>
    public bool RecordCursor {get;init;}=true;
    /// <summary>Count down three seconds before a recording starts.</summary>
    public bool RecordCountdown {get;init;}
    /// <summary>Record what the computer plays (default output loopback).</summary>
    public bool RecordSystemAudio {get;init;}
    /// <summary>Record the default microphone.</summary>
    public bool RecordMicrophone {get;init;}
    /// <summary>Seconds after which marks drawn during a recording fade away; 0 keeps them until cleared.</summary>
    public int RecordSketchFadeSeconds {get;init;}

    /// <summary>Every command that can own a global shortcut, in display order. New commands start unassigned to avoid stealing keys from other apps.</summary>
    public static readonly IReadOnlyList<(string Command,string Name)> Commands=[
        ("toolbar","캡처 도구 모음 열기"),("region","영역 캡처"),("window","창 캡처"),("display","현재 화면 캡처"),("delayed","3초 후 화면 캡처"),
        ("last","최근 캡처 편집"),("repeat","직전 영역 반복"),("desktop","모든 화면 캡처"),("pick-window","창 캡처 (추가 단축키)"),
        ("scroll","스크롤 캡처"),("ocr","텍스트·QR 바로 인식"),("home","Snaplet 열기"),("history","캡처 기록"),
        ("record","영역 녹화 (녹화 중이면 정지)"),("record-window","창 녹화"),("record-screen","현재 화면 녹화"),("record-pause","녹화 일시정지·이어서"),("record-draw","녹화 중 그리기 켜기·끄기")];
    public static List<HotkeyBinding> DefaultHotkeys()=>[
        new("toolbar",Key.D7,ModifierKeys.Control|ModifierKeys.Shift),
        new("region",Key.D1,ModifierKeys.Control|ModifierKeys.Shift),
        new("window",Key.D2,ModifierKeys.Control|ModifierKeys.Shift),
        new("display",Key.D3,ModifierKeys.Control|ModifierKeys.Shift),
        new("delayed",Key.D4,ModifierKeys.Control|ModifierKeys.Shift),
        new("last",Key.D5,ModifierKeys.Control|ModifierKeys.Shift),
        new("repeat",Key.D6,ModifierKeys.Control|ModifierKeys.Shift),
        new("desktop",Key.None,ModifierKeys.None),
        new("pick-window",Key.None,ModifierKeys.None),
        new("scroll",Key.None,ModifierKeys.None),
        new("ocr",Key.None,ModifierKeys.None),
        new("home",Key.None,ModifierKeys.None),
        new("history",Key.None,ModifierKeys.None),
        new("record",Key.None,ModifierKeys.None),
        new("record-window",Key.None,ModifierKeys.None),
        new("record-screen",Key.None,ModifierKeys.None),
        new("record-pause",Key.None,ModifierKeys.None),
        new("record-draw",Key.None,ModifierKeys.None)];
}

internal static class SettingsStore
{
    public static string DirectoryPath=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Snaplet");
    private static string FilePath=>Path.Combine(DirectoryPath,"settings.json");
    private static readonly JsonSerializerOptions Options=new() { WriteIndented=true,Converters={new JsonStringEnumConverter()} };

    public static AppSettings Load(out string? warning) {
        warning=null;
        if(!File.Exists(FilePath))return new();
        try {
            return Parse(File.ReadAllText(FilePath),out warning);
        } catch(Exception e) when(e is JsonException or IOException or InvalidDataException or ArgumentException or NotSupportedException) {
            warning="설정 파일을 읽지 못해 기본 설정으로 시작합니다. 원본 파일은 그대로 보존했습니다."; return new();
        }
    }

    /// <summary>Parses stored JSON and migrates it. Separate from file access so the self-test can exercise old files.</summary>
    internal static AppSettings Parse(string json,out string? warning) {
        var stored=JsonSerializer.Deserialize<AppSettings>(json,Options)??throw new InvalidDataException();
        return Normalize(stored,out warning);
    }

    /// <summary>
    /// Keeps every valid stored binding, adds commands introduced by newer versions (unassigned unless the default key is free),
    /// drops unknown commands and duplicates, and repairs missing fields. Earlier versions discarded the whole file when the
    /// shortcut count changed; this keeps user choices across updates.
    /// </summary>
    internal static AppSettings Normalize(AppSettings stored,out string? warning) {
        warning=null;
        var defaults=AppSettings.DefaultHotkeys();
        var known=AppSettings.Commands.Select(c=>c.Command).ToHashSet();
        var kept=new Dictionary<string,HotkeyBinding>();
        var used=new HashSet<(Key,ModifierKeys)>();
        bool dropped=false;
        foreach(var binding in stored.Hotkeys??[]) {
            if(binding is null || binding.Command is null || !known.Contains(binding.Command) || kept.ContainsKey(binding.Command)){dropped=true;continue;}
            if(binding.Key!=Key.None && !used.Add((binding.Key,binding.Modifiers))){kept[binding.Command]=binding with{Key=Key.None,Modifiers=ModifierKeys.None};dropped=true;continue;}
            kept[binding.Command]=binding.Key==Key.None?binding with{Modifiers=ModifierKeys.None}:binding;
        }
        // Schema 4 gives the capture toolbar a default shortcut. Older files stored it unassigned; treat that as "not chosen yet"
        // so it gets the default too, unless another command already uses that key.
        if(stored.SchemaVersion<4 && kept.TryGetValue("toolbar",out var toolbar) && !toolbar.Assigned)kept.Remove("toolbar");
        var hotkeys=new List<HotkeyBinding>();
        foreach(var (command,_) in AppSettings.Commands) {
            if(kept.TryGetValue(command,out var binding)){hotkeys.Add(binding);continue;}
            var fallback=defaults.First(d=>d.Command==command);
            hotkeys.Add(fallback.Key!=Key.None && used.Add((fallback.Key,fallback.Modifiers))?fallback:fallback with{Key=Key.None,Modifiers=ModifierKeys.None});
        }
        if(dropped)warning="일부 단축키 설정이 중복되거나 알 수 없어 해제했습니다. 설정 → 단축키에서 확인해 주세요.";
        var folder=string.IsNullOrWhiteSpace(stored.SaveFolder) || !Path.IsPathFullyQualified(stored.SaveFolder)?new AppSettings().SaveFolder:stored.SaveFolder;
        var escape=Enum.IsDefined(stored.EscapeAction)?stored.EscapeAction:EscapeAction.None;
        var iconAction=Enum.IsDefined(stored.IconAction)?stored.IconAction:IconAction.Toolbar;
        var windowStyle=Enum.IsDefined(stored.WindowStyle)?stored.WindowStyle:WindowCaptureStyle.Plain;
        // Files without SchemaVersion deserialize with the current one, so the legacy field itself marks an old file.
        var after=stored.ShowPreview==false?AfterCaptureAction.None:Enum.IsDefined(stored.AfterCapture)?stored.AfterCapture:AfterCaptureAction.Popup;
        return stored with{SchemaVersion=AppSettings.CurrentSchema,RecordFps=stored.RecordFps==60?60:30,RecordSketchFadeSeconds=stored.RecordSketchFadeSeconds is 3 or 6?stored.RecordSketchFadeSeconds:0,Hotkeys=hotkeys,SaveFolder=folder,FileNameTemplate=string.IsNullOrWhiteSpace(stored.FileNameTemplate)?Capture.Core.FileNameTemplate.Default:stored.FileNameTemplate,EscapeAction=escape,IconAction=iconAction,WindowStyle=windowStyle,AfterCapture=after,ShowPreview=null};
    }

    public static void Save(AppSettings settings) {
        Directory.CreateDirectory(DirectoryPath);
        var temp=FilePath+".tmp";
        File.WriteAllText(temp,JsonSerializer.Serialize(settings,Options));
        File.Move(temp,FilePath,true);
    }
}
