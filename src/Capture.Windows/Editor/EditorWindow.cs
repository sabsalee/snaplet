using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Capture.Core;
using Microsoft.Win32;
using Capture.Windows.UI;
using Capture.Windows.Platform;

namespace Capture.Windows.Editor;

/// <summary>Source pixels and editable objects survive hiding and reopening this window.</summary>
public sealed class EditorWindow : Window
{
    private readonly BitmapSource source;
    private readonly EditableDocument document;
    private readonly EditorSurface surface;
    private readonly ScrollViewer scroll;
    private readonly Grid stage=new();
    private readonly Grid workspace=new();
    private readonly Canvas textLayer=new();
    /// <summary>Paints text being typed with the export renderer, so it looks the same before and after Ctrl+Enter.</summary>
    private readonly TypingPreview typingPreview=new() {IsHitTestVisible=false};
    private readonly Border backdropFrame=new();
    private Button? backdropButton;
    private readonly Border backdropShadow=new() {Background=Brushes.Black};
    private readonly StackPanel propertyRow=new() {Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center};
    private readonly StackPanel propertyDetails=new() {Margin=new Thickness(0,6,0,0)};
    private readonly Border detailsFrame=new() {BorderThickness=new Thickness(0,1,0,0),Margin=new Thickness(0,4,0,2),Padding=new Thickness(4,0,4,0)};
    private readonly Border inspector;
    private readonly LayerPanel layers;
    private readonly Border layerTab;
    /// <summary>The layer panel stays open for the next editor once opened, until it is closed again.</summary>
    private static bool layersOpen;
    private readonly TextBlock status=new(),dimensions=new(),zoomText=new(),hoverHex=new() {Text="—"};
    private readonly Border statusToast,viewInfoBox;
    private readonly System.Windows.Shapes.Ellipse hoverSwatch=new() {Width=14,Height=14,StrokeThickness=1,Margin=new Thickness(0,0,6,0),VerticalAlignment=VerticalAlignment.Center};
    private readonly List<(AnnotationKind? Kind,Button Button)> toolButtons=[];
    private readonly Button moreToolSlot;
    private readonly Action<double> layoutTools;
    // Toolbar buttons are 36 px wide with 2 px margins; the first eight tools stay inline before the colour readout.
    private const double ToolSlotWidth=40;
    private const int CoreToolCount=8;
    private readonly Dictionary<AnnotationKind,(ColorRgba Color,double Size,AnnotationStyle Style)> toolStyles=[];
    private bool hideAfterExport=true,inspectorExpanded,inspectorCollapsed,darkTheme;
    private ColorRgba? hoverColor;
    private bool fitMode=true,syncingControls,closingForExit;
    private int revision;
    private int exporting;
    internal bool IsExporting=>exporting>0;
    private TextBox? textEditor;
    private Annotation? editingText;
    private bool newText,composingText;
    private Guid? selectionBeforeTextEdit;
    private (ColorRgba Ink,double Thickness,AnnotationStyle Style) styleBeforeTextEdit;
    private readonly HashSet<Key> nudgeKeys=[];
    internal TextBox? ActiveTextEditor=>textEditor;
    internal bool UsesDarkTheme=>darkTheme;
    /// <summary>Shows the set-and-forget property controls (finish, alignment, radius, tail width) below the compact row.</summary>
    internal bool InspectorExpanded {get=>inspectorExpanded;set{inspectorExpanded=value;SyncInspector();}}
    private string? savedPath;
    public long EstimatedImageBytes => (long)source.PixelWidth*source.PixelHeight*4 + document.RetainedImageBytes*2;
    public event Action<BitmapSource>? OcrRequested;
    public event Func<Task>? AddCaptureRequested;
    public event Action<BitmapSource>? RasterizedRequested;
    public event Action<BitmapSource>? PinRequested;
    /// <summary>Optional copy/save when Esc closes an idle editor (set from app settings).</summary>
    public EscapeAction EscapeAction {get;set;}
    public string? EscapeSaveFolder {get;set;}
    private string? projectPath;
    /// <summary>The ".snaplet" file this editor saves to; its name stays in the title bar so a save is visible afterwards.</summary>
    internal string? ProjectPath
    {
        get=>projectPath;
        set{projectPath=value;Title=value is null?"Snaplet — 이미지 편집":$"{Path.GetFileNameWithoutExtension(value)} — Snaplet";}
    }
    // Secondary tools, shown inline while the toolbar has room. Once it runs out they fold behind ··· from the end,
    // and the last one chosen there takes the slot before ··· like the reference app.
    private static readonly AnnotationKind[] MoreTools=[AnnotationKind.Blur,AnnotationKind.Highlight,AnnotationKind.Spotlight,AnnotationKind.Step,AnnotationKind.Ellipse,AnnotationKind.Line,AnnotationKind.Magnifier];
    // The opaque cover (AnnotationKind.Solid) is no longer a tool: a filled rectangle does the same. Old documents still draw theirs.

    public EditorWindow(BitmapSource image,EditableDocument? existingDocument=null,bool closeOnDismiss=false)
    {
        ArgumentNullException.ThrowIfNull(image);
        source=image.IsFrozen?image:BitmapFrame.Create(image);if(source.CanFreeze && !source.IsFrozen)source.Freeze();
        document=existingDocument ?? new(source.PixelWidth,source.PixelHeight);
        if(document.Width!=source.PixelWidth || document.Height!=source.PixelHeight)throw new ArgumentException("문서와 이미지 크기가 다릅니다.");
        surface=new(source,document) {HorizontalAlignment=HorizontalAlignment.Left,VerticalAlignment=VerticalAlignment.Top};
        ApplyTheme(EditorTheme.SystemUsesDark());
        Title="Snaplet — 이미지 편집";Width=1180;Height=800;MinWidth=700;MinHeight=450;
        // Windows opens new windows on the primary monitor and can cascade them past the taskbar on a small screen.
        // Open on the monitor the capture came from instead (OpenAt), centred in its work area, and keep the window inside it.
        SourceInitialized+=(_,_)=>PlaceOnMonitor(OpenAt);
        SetResourceReference(BackgroundProperty,"PageBrush");SetResourceReference(ForegroundProperty,"TextBrush");Ui.Dress(this);
        var root=new DockPanel();Content=root;
        // One toolbar row: pin · copy · save · file drag | crop · backdrop | tools ··· | colour under cursor · image menu. No bottom bar.
        var toolbar=new DockPanel {LastChildFill=true,Height=52};toolbar.SetResourceReference(Panel.BackgroundProperty,"ToolbarBrush");
        var toolbarFrame=new Border {Child=toolbar,BorderThickness=new Thickness(0,0,0,1)};toolbarFrame.SetResourceReference(Border.BorderBrushProperty,"BorderBrush");
        DockPanel.SetDock(toolbarFrame,Dock.Top);root.Children.Add(toolbarFrame);
        var actions=new StackPanel {Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(8,0,2,0)};DockPanel.SetDock(actions,Dock.Left);toolbar.Children.Add(actions);
        // Handing the result out comes first, at the far left: pin · copy · save, then the file handle.
        ToolButton(actions,"pin","편집 결과 고정",()=>{if(!FinishTextEdit(true))return;PinRequested?.Invoke(BackdropRenderer.Export(source,document));});
        ToolButton(actions,"copy","복사 · Ctrl+C · Alt를 누르면 창 유지",async()=>await CopyAsync());
        ToolButton(actions,"save","저장 · Ctrl+S / 다른 이름으로 저장 · Ctrl+Shift+S · Alt를 누르면 창 유지",()=>Save(false));
        FileDragButton(actions);
        Divider(actions);
        ToolButton(actions,"region","자르기 · C",StartCrop);
        backdropButton=ToolButton(actions,"backdrop","배경 꾸미기 · 여백·그라데이션·그림자·둥근 모서리",()=>{});backdropButton.Click+=(_,_)=>ToggleBackdropPanel();
        // Adding another capture to this image is one click away, as in the reference toolbar; the ··· menu and Ctrl+Shift+A keep working.
        ToolButton(actions,"add-capture","캡처 추가 · Ctrl+Shift+A · 새로 캡처한 이미지를 이 편집창에 넣기",()=>_=CaptureIntoDocumentAsync());
        Divider(actions);
        var info=new StackPanel {Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(4,0,8,0)};DockPanel.SetDock(info,Dock.Right);toolbar.Children.Add(info);
        var hoverValue=new StackPanel {Orientation=Orientation.Horizontal};hoverValue.Children.Add(hoverSwatch);hoverValue.Children.Add(hoverHex);
        hoverSwatch.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,"BorderBrush");
        var hoverInfo=InfoBlock(hoverValue,"Tab 복사");hoverInfo.ToolTip="커서 아래 색 · Tab으로 HEX 복사 · I 스포이트·대비 검사";hoverInfo.MinWidth=96;info.Children.Add(hoverInfo);
        System.Windows.Automation.AutomationProperties.SetName(hoverInfo,"커서 아래 색");
        // Image size and zoom float in a small rounded box at the canvas's bottom right; both still open their menus on click.
        var viewInfo=new StackPanel {Orientation=Orientation.Horizontal};
        var sizeButton=new Button {Content=dimensions,ToolTip="내보내기 크기 (배경·내보내기 배율 포함) · 클릭하여 변경",Padding=new Thickness(8,3,8,3),MinHeight=0,MinWidth=0,Height=26,Style=(Style)Application.Current.FindResource("EditorIconButton")};
        System.Windows.Automation.AutomationProperties.SetName(sizeButton,"이미지 크기");viewInfo.Children.Add(sizeButton);sizeButton.Click+=(_,_)=>ShowSizePopup(sizeButton);
        var infoDivider=new Border {Width=1,Height=14,Margin=new Thickness(1,0,1,0),VerticalAlignment=VerticalAlignment.Center};infoDivider.SetResourceReference(Border.BackgroundProperty,"BorderBrush");viewInfo.Children.Add(infoDivider);
        var zoomButton=new Button {Content=zoomText,ToolTip="확대율 · 클릭하여 보기 옵션",Padding=new Thickness(8,3,8,3),MinHeight=0,MinWidth=0,Height=26,Style=(Style)Application.Current.FindResource("EditorIconButton")};
        System.Windows.Automation.AutomationProperties.SetName(zoomButton,"확대율");viewInfo.Children.Add(zoomButton);
        foreach(var text in new[]{dimensions,zoomText}){text.FontSize=12;text.FontWeight=FontWeights.SemiBold;text.VerticalAlignment=VerticalAlignment.Center;text.SetResourceReference(TextBlock.ForegroundProperty,"TextBrush");}
        viewInfoBox=new Border {Child=viewInfo,CornerRadius=new CornerRadius(8),BorderThickness=new Thickness(1),Padding=new Thickness(2),
            HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Bottom,Margin=new Thickness(0,0,22,22),
            Effect=new System.Windows.Media.Effects.DropShadowEffect {BlurRadius=10,ShadowDepth=1,Direction=270,Opacity=.14}};
        viewInfoBox.SetResourceReference(Border.BackgroundProperty,"FloatingBrush");viewInfoBox.SetResourceReference(Border.BorderBrushProperty,"FloatingBorderBrush");
        System.Windows.Automation.AutomationProperties.SetName(viewInfoBox,"이미지 크기와 확대율");
        zoomButton.Click+=(_,_)=>{
            var menu=Menu();Item(menu,"화면 맞춤 · Ctrl+0",()=>{fitMode=true;Fit();});Item(menu,"100% · Ctrl+1",SetActualSize);Item(menu,"선택 영역 확대 · Ctrl+2",ZoomToSelection);
            Item(menu,"빠른 확대 · Z",QuickZoom);Item(menu,"선택 왼쪽 위 확대 · Q",()=>ZoomToCorner(false));Item(menu,"선택 오른쪽 아래 확대 · W",()=>ZoomToCorner(true));
            Item(menu,"확대 · Ctrl++",()=>ChangeZoom(1.25));Item(menu,"축소 · Ctrl+-",()=>ChangeZoom(.8));
            zoomButton.ContextMenu=menu;menu.PlacementTarget=zoomButton;menu.IsOpen=true;
        };
        var imageMenu=ToolButton(info,"menu","이미지 메뉴 · 실행 취소·저장·인쇄·회전·자르기 비율",()=>{});
        imageMenu.Click+=(_,_)=>ShowImageMenu(imageMenu);
        var toolStrip=new StackPanel {Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center};
        toolbar.Children.Add(new ScrollViewer {Content=toolStrip,HorizontalScrollBarVisibility=ScrollBarVisibility.Hidden,VerticalScrollBarVisibility=ScrollBarVisibility.Disabled});
        // The toolbar doubles as the title bar. Windows' minimize/maximize/close give way to one close button in the toolbar's own
        // icon style at the far right; double-clicking empty toolbar space still maximizes and the taskbar still minimizes.
        var captionHost=new StackPanel {Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,0,8,0)};
        var closeButton=ToolButton(captionHost,"close","닫기",Close);
        System.Windows.Automation.AutomationProperties.SetAutomationId(closeButton,"EditorClose");
        if(!WindowFrame.Unify(this,toolbar,52,captionHost))captionHost.Children.Clear();
        void Tool(string glyph,string tip,AnnotationKind? kind) {var b=ToolButton(toolStrip,glyph,tip,()=>SetTool(kind));toolButtons.Add((kind,b));}
        Tool("select","선택 · V",null);Tool("arrow","화살표 · A",AnnotationKind.Arrow);Tool("text","글자 · T",AnnotationKind.Text);
        Tool("rectangle","사각형 · R",AnnotationKind.Rectangle);Tool("pixelate","모자이크 가림 · M",AnnotationKind.Pixelate);Tool("pen","펜 · P",AnnotationKind.Pen);
        foreach(var kind in MoreTools)Tool(ToolGlyph(kind),ToolTipOf(kind),kind);
        var inlineTools=toolButtons.Count;
        moreToolSlot=ToolButton(toolStrip,ToolGlyph(AnnotationKind.Line),ToolTipOf(AnnotationKind.Line),()=>{});
        moreToolSlot.Click+=(_,_)=>SetTool(toolButtons.Single(x=>x.Button==moreToolSlot).Kind);toolButtons.Add((AnnotationKind.Line,moreToolSlot));
        var more=ToolButton(toolStrip,"more","더 보기 · 캡처 추가·이미지 붙여넣기·스포이트·접힌 도구",()=>{});
        double hoverWidth=0;
        layoutTools=toolbarWidth=>{
            if(hoverInfo.IsVisible)hoverWidth=Math.Max(hoverWidth,hoverInfo.ActualWidth);
            if(double.IsNaN(toolbarWidth))toolbarWidth=toolbar.ActualWidth;
            var room=toolbarWidth-actions.ActualWidth-(info.ActualWidth-hoverInfo.ActualWidth)-more.ActualWidth-24;
            // The colour readout gives way before the core tools do.
            var showHover=room-hoverWidth>=CoreToolCount*ToolSlotWidth;
            hoverInfo.Visibility=showHover?Visibility.Visible:Visibility.Collapsed;if(showHover)room-=hoverWidth;
            var fit=(int)(room/ToolSlotWidth);var shown=fit>=inlineTools?inlineTools:Math.Max(2,fit-1);
            for(int i=0;i<inlineTools;i++)toolButtons[i].Button.Visibility=i<shown?Visibility.Visible:Visibility.Collapsed;
            moreToolSlot.Visibility=shown<inlineTools?Visibility.Visible:Visibility.Collapsed;
            var slotKind=toolButtons[inlineTools].Kind;
            if(shown<inlineTools && !toolButtons.Take(inlineTools).Any(x=>x.Kind==slotKind && x.Button.Visibility==Visibility.Collapsed))
                ShowInMoreSlot(surface.Tool is AnnotationKind current && IsFolded(current)?current:toolButtons[shown].Kind!.Value);
        };
        toolbar.SizeChanged+=(_,_)=>layoutTools(toolbar.ActualWidth);
        more.Click+=(_,_)=>{
            var menu=Menu();
            Item(menu,"캡처 추가 · Ctrl+Shift+A",()=>_=CaptureIntoDocumentAsync());
            Item(menu,"이미지 붙여넣기 · Ctrl+V",PasteImage);Item(menu,"이미지 파일 추가 · Ctrl+O",InsertImageFile);
            Item(menu,"스포이트·대비 검사 · I",StartColorPick);Item(menu,"측정자 · U",StartMeasure);
            var folded=toolButtons.Take(inlineTools).Where(x=>x.Button.Visibility==Visibility.Collapsed).ToList();
            if(folded.Count>0)menu.Items.Add(new Separator());
            foreach(var entry in folded){var kind=entry.Kind;Item(menu,entry.Button.ToolTip?.ToString() ?? ToolName(kind),()=>SetTool(kind));}
            more.ContextMenu=menu;menu.PlacementTarget=more;menu.IsOpen=true;
        };
        backdropPanel.SetResourceReference(Border.BackgroundProperty,"ToolbarBrush");backdropPanel.SetResourceReference(Border.BorderBrushProperty,"BorderBrush");backdropPanel.SetResourceReference(TextElement.ForegroundProperty,"TextBrush");
        var body=new DockPanel();DockPanel.SetDock(backdropPanel,Dock.Left);body.Children.Add(backdropPanel);
        // Objects front to back, docked at the right edge; the canvas refits beside it.
        layers=new LayerPanel(surface,document,()=>FinishTextEdit(true));DockPanel.SetDock(layers,Dock.Right);body.Children.Add(layers);
        layers.CloseRequested+=()=>ShowLayers(false);layers.Notice+=text=>status.Text=text;
        body.Children.Add(workspace);root.Children.Add(body);
        stage.Children.Add(surface);stage.Children.Add(textLayer);textLayer.Children.Add(typingPreview);
        stage.HorizontalAlignment=HorizontalAlignment.Left;stage.VerticalAlignment=VerticalAlignment.Top;
        backdropShadow.HorizontalAlignment=HorizontalAlignment.Left;backdropShadow.VerticalAlignment=VerticalAlignment.Top;backdropShadow.IsHitTestVisible=false;
        var frameGrid=new Grid();frameGrid.Children.Add(backdropShadow);frameGrid.Children.Add(stage);backdropFrame.Child=frameGrid;
        // A ScrollViewer stretches its content: without these the backdrop fills the whole view and the image sits in its top-left corner.
        backdropFrame.HorizontalAlignment=HorizontalAlignment.Center;backdropFrame.VerticalAlignment=VerticalAlignment.Center;
        scroll=new ScrollViewer {Content=backdropFrame,HorizontalScrollBarVisibility=ScrollBarVisibility.Auto,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,Padding=new Thickness(30),HorizontalContentAlignment=HorizontalAlignment.Center,VerticalContentAlignment=VerticalAlignment.Center};workspace.Children.Add(scroll);
        AcceptDroppedImages();
        // Floating, icon-only property panel at the top right below the toolbar; it overlays the canvas instead of shifting it.
        detailsFrame.Child=propertyDetails;detailsFrame.SetResourceReference(Border.BorderBrushProperty,"DividerBrush");
        var panel=new StackPanel();panel.Children.Add(propertyRow);panel.Children.Add(detailsFrame);
        inspector=new Border {CornerRadius=new CornerRadius(12),BorderThickness=new Thickness(1),Padding=new Thickness(6,4,6,4),MinHeight=44,Child=panel,
            HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Top,Margin=new Thickness(0,10,14,0),
            Effect=new System.Windows.Media.Effects.DropShadowEffect {BlurRadius=14,ShadowDepth=2,Direction=270,Opacity=.18}};
        inspector.SetResourceReference(Border.BackgroundProperty,"FloatingBrush");inspector.SetResourceReference(Border.BorderBrushProperty,"FloatingBorderBrush");
        System.Windows.Automation.AutomationProperties.SetName(inspector,"속성 패널");
        workspace.Children.Add(inspector);
        // Transient messages replace the old status footer; the reference editor has none.
        status.FontSize=12;status.TextWrapping=TextWrapping.Wrap;status.SetResourceReference(TextBlock.ForegroundProperty,"TextBrush");
        statusToast=new Border {Child=status,CornerRadius=new CornerRadius(8),Padding=new Thickness(10,6,10,6),Margin=new Thickness(14,0,200,14),MaxWidth=640,BorderThickness=new Thickness(1),
            HorizontalAlignment=HorizontalAlignment.Left,VerticalAlignment=VerticalAlignment.Bottom,IsHitTestVisible=false,Visibility=Visibility.Collapsed};
        statusToast.SetResourceReference(Border.BackgroundProperty,"FloatingBrush");statusToast.SetResourceReference(Border.BorderBrushProperty,"FloatingBorderBrush");
        workspace.Children.Add(statusToast);
        workspace.Children.Add(viewInfoBox);
        // A tab on the canvas's right edge opens the layer panel; it hides while the panel is open.
        var layerButton=Ui.IconButton("layers","레이어 · Ctrl+L",()=>ShowLayers(true),34);
        layerTab=new Border {Child=layerButton,CornerRadius=new CornerRadius(8,0,0,8),BorderThickness=new Thickness(1,1,0,1),Padding=new Thickness(2,4,1,4),
            HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Center,
            Effect=new System.Windows.Media.Effects.DropShadowEffect {BlurRadius=10,ShadowDepth=1,Direction=180,Opacity=.14}};
        layerTab.SetResourceReference(Border.BackgroundProperty,"FloatingBrush");layerTab.SetResourceReference(Border.BorderBrushProperty,"FloatingBorderBrush");
        System.Windows.Automation.AutomationProperties.SetName(layerTab,"레이어 패널 열기");
        workspace.Children.Add(layerTab);
        ShowLayers(layersOpen);
        var toastTimer=new DispatcherTimer {Interval=TimeSpan.FromSeconds(4)};toastTimer.Tick+=(_,_)=>{toastTimer.Stop();statusToast.Visibility=Visibility.Collapsed;};
        System.ComponentModel.DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty,typeof(TextBlock)).AddValueChanged(status,(_,_)=>{
            toastTimer.Stop();statusToast.Visibility=string.IsNullOrEmpty(status.Text)?Visibility.Collapsed:Visibility.Visible;if(statusToast.Visibility==Visibility.Visible)toastTimer.Start();
        });
        Closed+=(_,_)=>toastTimer.Stop();
        surface.MeasureAt=MeasureSpan;
        surface.MeasureCopyRequested+=span=>{
            var size=$"{span.Right-span.Left}×{span.Bottom-span.Top}";
            try{Clipboard.SetText(size);status.Text=size+" 복사됨";}catch(System.Runtime.InteropServices.ExternalException){status.Text=size+" · 다른 앱이 클립보드를 사용 중입니다";}
        };
        surface.MouseMove+=(_,e)=>UpdateHoverColor(surface.PointerPosition(e.GetPosition(surface)));
        surface.MouseLeave+=(_,_)=>UpdateHoverColor(null);
        void OnPreference(object? sender,UserPreferenceChangedEventArgs e){if(e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color)Dispatcher.BeginInvoke(()=>{ApplyTheme(EditorTheme.SystemUsesDark());SyncInspector();});}
        SystemEvents.UserPreferenceChanged+=OnPreference;Closed+=(_,_)=>SystemEvents.UserPreferenceChanged-=OnPreference;
        Point? panStart=null;double panX=0,panY=0;
        scroll.PreviewMouseDown+=(_,e)=>{
            if(textEditor!=null)return;
            if(e.ChangedButton!=MouseButton.Right && !(e.ChangedButton==MouseButton.Left && Keyboard.IsKeyDown(Key.Space)))return;
            surface.CancelGesture();panStart=e.GetPosition(scroll);panX=scroll.HorizontalOffset;panY=scroll.VerticalOffset;scroll.CaptureMouse();e.Handled=true;
        };
        scroll.PreviewMouseMove+=(_,e)=>{if(panStart is Point p){var at=e.GetPosition(scroll);scroll.ScrollToHorizontalOffset(panX+p.X-at.X);scroll.ScrollToVerticalOffset(panY+p.Y-at.Y);e.Handled=true;}};
        scroll.PreviewMouseUp+=(_,e)=>{if(panStart!=null){panStart=null;scroll.ReleaseMouseCapture();e.Handled=true;}};
        scroll.LostMouseCapture+=(_,_)=>panStart=null;
        var edgePan=new DispatcherTimer {Interval=TimeSpan.FromMilliseconds(20)};
        edgePan.Tick+=(_,_)=>{
            if(!surface.IsDragging || !surface.IsMouseCaptured || Mouse.LeftButton!=MouseButtonState.Pressed){edgePan.Stop();return;}
            PanDragAt(Mouse.GetPosition(scroll));
        };
        surface.MouseMove+=(_,_)=>{if(surface.IsDragging && surface.IsMouseCaptured)edgePan.Start();};
        Deactivated+=(_,_)=>edgePan.Stop();Closed+=(_,_)=>edgePan.Stop();
        // Viewport dimensions are current here; SizeChanged can still expose the previous layout.
        scroll.ScrollChanged+=(_,e)=>{if(fitMode && (e.ViewportWidthChange!=0 || e.ViewportHeightChange!=0))Fit();};
        PreviewMouseWheel+=(_,e)=>{if(textEditor==null && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)){ChangeZoom(e.Delta>0?1.25:.8,e.GetPosition(scroll));e.Handled=true;}};
        surface.ColorPickRequested+=PickColor;
        Deactivated+=(_,_)=>{if(colorPopup!=null)colorPopup.IsOpen=false;};Activated+=(_,_)=>{if(colorPopup!=null && surface.PickColorTool)colorPopup.IsOpen=true;};
        document.Changed+=(_,_)=>{pickCache=null;revision++;if(fitMode)Fit();SyncStage();UpdateStatus();SyncInspector();if(BackdropPanelShown && document.Backdrop!=shownBackdrop && Mouse.Captured is not Thumb)BuildBackdropPanel();};
        surface.OperationFailed+=message=>NoticeWindow.Alert(this,"편집 작업",message);
        surface.PointerHintChanged+=hint=>{if(textEditor==null && !string.IsNullOrEmpty(hint))status.Text=hint;};
        surface.SelectionChanged+=SyncInspector;surface.SelectionChanged+=()=>{if(surface.RegionActive)UpdateCropStatus();};surface.TextEditRequested+=BeginTextEdit;
        surface.TypingStyleChanged=()=>{if(textEditor==null || editingText is not Annotation typed)return false;editingText=typed with {Color=surface.Ink,Thickness=surface.Thickness,Style=surface.InkStyle};UpdateTextEditorLayout();textEditor.Focus();return true;};
        PreviewKeyDown+=OnKey;
        PreviewKeyUp+=(_,e)=>NudgeKeyUp(e.Key);
        surface.LostKeyboardFocus+=(_,_)=>FinishNudge();
        Deactivated+=(_,_)=>FinishNudge();
        PreviewMouseDown+=(_,e)=>{
            FinishNudge();
            if(textEditor==null || textEditor.IsMouseOver || inspector.IsMouseOver)return;
            // A click on the canvas only finishes typing and leaves the text selected, like the reference app; it never starts another text.
            var onCanvas=e.ChangedButton==MouseButton.Left && scroll.IsMouseOver;
            if(!FinishTextEdit(true) || onCanvas)e.Handled=true;
        };
        Closing+=(_,e)=>{if(closeOnDismiss){closingForExit=true;return;}if(!closingForExit){e.Cancel=true;if(!FinishTextEdit(true))return;Hide();}};
        Closed+=(_,_)=>closingForExit=true;
        Loaded+=(_,_)=>{Fit();surface.Selected=document.Annotations.FirstOrDefault()?.Id;surface.Focus();SyncInspector();};
        void UpdateZoom()=>zoomText.Text=$"{surface.Zoom*VisualTreeHelper.GetDpi(surface).DpiScaleX:P0}";
        surface.LayoutUpdated+=(_,_)=>UpdateZoom();
    }
    private static Button ToolButton(Panel parent,string glyph,string tip,Action action)
    {
        var button=new Button {Content=Ui.Icon(glyph),ToolTip=tip,MinWidth=36,Height=36,Margin=new Thickness(2),Padding=new Thickness(7,2,7,2),FontSize=21,Background=Brushes.Transparent,BorderThickness=new Thickness(0),Cursor=Cursors.Hand};
        button.SetResourceReference(ForegroundProperty,"TextBrush");
        button.Style=(Style)Application.Current.FindResource("EditorIconButton");
        Ui.BindIcon((FrameworkElement)button.Content,button);
        System.Windows.Automation.AutomationProperties.SetName(button,tip.Split('·')[0].Trim());
        ToolTipService.SetInitialShowDelay(button,450);ToolTipService.SetShowDuration(button,10000);
        button.Click+=(_,_)=>action();parent.Children.Add(button);return button;
    }
    private static MenuItem Item(ContextMenu menu,string title,Action action){var item=new MenuItem {Header=title};item.Click+=(_,_)=>action();menu.Items.Add(item);return item;}
    private ContextMenu Menu()=>EditorTheme.Themed(new ContextMenu(),darkTheme);
    private Border PopupFrame(UIElement child,double padding)
    {
        var frame=new Border {Child=child,BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(10),Padding=new Thickness(padding)};
        frame.SetResourceReference(Border.BackgroundProperty,"FloatingBrush");frame.SetResourceReference(Border.BorderBrushProperty,"FloatingBorderBrush");
        return EditorTheme.Themed(frame,darkTheme);
    }
    private static void Divider(Panel parent)
    {
        var line=new Border {Width=1,Height=22,Margin=new Thickness(5,0,5,0),VerticalAlignment=VerticalAlignment.Center};line.SetResourceReference(Border.BackgroundProperty,"BorderBrush");parent.Children.Add(line);
    }
    /// <summary>Value over a small caption, as on the right side of the reference toolbar.</summary>
    private static StackPanel InfoBlock(UIElement value,string caption)
    {
        var block=new StackPanel {Margin=new Thickness(8,0,8,0),VerticalAlignment=VerticalAlignment.Center};
        foreach(var text in value is Panel row?row.Children.OfType<TextBlock>():value is TextBlock single?[single]:[]) {
            text.FontSize=13;text.FontWeight=FontWeights.SemiBold;text.VerticalAlignment=VerticalAlignment.Center;text.SetResourceReference(TextBlock.ForegroundProperty,"TextBrush");
        }
        block.Children.Add(value);
        var label=new TextBlock {Text=caption,FontSize=10.5};label.SetResourceReference(TextBlock.ForegroundProperty,"MutedBrush");block.Children.Add(label);
        return block;
    }
    /// <summary>Drag the edited image out as a PNG file, like the file handle in the reference toolbar.</summary>
    private void FileDragButton(Panel parent)
    {
        var button=ToolButton(parent,"file","끌어서 파일로 놓기 · 다른 앱이나 폴더에 PNG로 전달",()=>status.Text="이 손잡이를 끌어 다른 앱이나 폴더에 PNG 파일로 놓으세요.");
        var handle=new StackPanel {Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center};
        var glyph=button.Content as FrameworkElement;var pill=new Border {Child=handle,CornerRadius=new CornerRadius(8),BorderThickness=new Thickness(1),Padding=new Thickness(6,3,6,3)};
        pill.SetResourceReference(Border.BorderBrushProperty,"BorderBrush");button.Content=pill;button.Height=34;
        // Compact in the toolbar: grip · file · grip, with the explanation in the tooltip.
        if(glyph!=null){glyph.Width=glyph.Height=16;handle.Children.Add(Ui.Grip());handle.Children.Add(glyph);}handle.Children.Add(Ui.Grip());
        button.Cursor=Cursors.SizeAll;
        Point? pressed=null;
        button.PreviewMouseLeftButtonDown+=(_,e)=>pressed=e.GetPosition(button);
        button.PreviewMouseLeftButtonUp+=(_,_)=>pressed=null;
        button.PreviewMouseMove+=(_,e)=>{
            if(pressed is not Point p || e.LeftButton!=MouseButtonState.Pressed)return;
            var at=e.GetPosition(button);
            if(Math.Abs(at.X-p.X)<SystemParameters.MinimumHorizontalDragDistance && Math.Abs(at.Y-p.Y)<SystemParameters.MinimumVerticalDragDistance)return;
            pressed=null;e.Handled=true;if(!FinishTextEdit(true))return;document.EndEdit();
            try {
                var folder=Path.Combine(Path.GetTempPath(),"Snaplet");Directory.CreateDirectory(folder);
                var path=Path.Combine(folder,ImageActions.DefaultName());ImageActions.Save(BackdropRenderer.Export(source,document),path);
                draggingOut=true;try{DragDrop.DoDragDrop(button,new DataObject(DataFormats.FileDrop,new[]{path}),DragDropEffects.Copy);}finally{draggingOut=false;}
            } catch(Exception error) when(error is IOException or UnauthorizedAccessException or InvalidOperationException){ShowError("파일 드래그",error);}
        };
    }
    private void ShowImageMenu(Button anchor)
    {
        var menu=Menu();
        Item(menu,"실행 취소 · Ctrl+Z",()=>{if(!FinishTextEdit(true))return;surface.CancelGesture();document.Undo();}).IsEnabled=document.CanUndo;
        Item(menu,"다시 실행 · Ctrl+Y",()=>{if(!FinishTextEdit(true))return;surface.CancelGesture();document.Redo();}).IsEnabled=document.CanRedo;
        menu.Items.Add(new Separator());
        // Crop, backdrop and export size have their own buttons (toolbar, and the size box at the canvas corner), so the menu keeps only what has none.
        Item(menu,"전체 캔버스 보기",()=>{if(!FinishTextEdit(true))return;surface.ClearCrop();document.ResetCrop();});
        var snapping=new MenuItem {Header="객체 가장자리·중심에 맞추기 · Ctrl 일시 해제",IsCheckable=true,IsChecked=surface.SnapToObjects};
        snapping.Click+=(_,_)=>surface.SnapToObjects=snapping.IsChecked;menu.Items.Add(snapping);
        Item(menu,"선택 객체 복제 · Ctrl+D",surface.DuplicateSelected);Item(menu,"선택 객체 삭제 · Delete",surface.DeleteSelected);
        menu.Items.Add(new Separator());Item(menu,"다른 이름으로 저장 · Ctrl+Shift+S",()=>Save(true));Item(menu,"프로젝트로 저장…",SaveProject);Item(menu,"인쇄 · Ctrl+P",Print);
        Item(menu,"텍스트 추출",()=>{if(!FinishTextEdit(true))return;OcrRequested?.Invoke(ImageRenderer.Render(source,document));});
        var turn=new MenuItem {Header="회전·뒤집기 (객체를 합쳐 새 편집창)"};
        foreach(var (label,kind) in new[]{("왼쪽으로 회전",ImageTurn.Left),("오른쪽으로 회전",ImageTurn.Right),("좌우 뒤집기",ImageTurn.FlipHorizontal),("상하 뒤집기",ImageTurn.FlipVertical)}) {
            var item=new MenuItem {Header=label};var chosen=kind;
            item.Click+=(_,_)=>{if(!FinishTextEdit(true))return;document.EndEdit();RasterizedRequested?.Invoke(ImageActions.Turn(ImageRenderer.Render(source,document),chosen));Hide();};turn.Items.Add(item);
        }
        menu.Items.Add(turn);
        var aspect=new MenuItem {Header="자르기 비율"};
        foreach(var (label,ratio) in new (string,double?)[]{("자유",null),("1:1",1d),("4:3",4/3d),("3:2",1.5),("16:9",16/9d),("9:16",9/16d)}) {
            var item=new MenuItem {Header=label,IsCheckable=true,IsChecked=surface.CropAspect==ratio};var chosen=ratio;
            item.Click+=(_,_)=>{surface.SetCropAspect(chosen);UpdateCropStatus();};aspect.Items.Add(item);
        }
        menu.Items.Add(aspect);
        Item(menu,"합쳐서 새 편집창",()=>{if(!FinishTextEdit(true))return;RasterizedRequested?.Invoke(ImageRenderer.Render(source,document));});
        var hide=new MenuItem {Header="복사·저장 후 숨기기",IsCheckable=true,IsChecked=hideAfterExport};hide.Click+=(_,_)=>hideAfterExport=hide.IsChecked;menu.Items.Add(hide);
        anchor.ContextMenu=menu;menu.PlacementTarget=anchor;menu.IsOpen=true;
    }
    private void ApplyTheme(bool dark)
    {
        darkTheme=dark;EditorTheme.Themed(this,dark);workspace.Background=EditorTheme.Checker(dark);
        WindowAppearance.SetDarkChrome(this,dark);WindowAppearance.Apply(this,dark);
    }
    private void UpdateHoverColor(PointD? at)
    {
        hoverColor=at is PointD p && !surface.IsDragging?SampleColor(p):null;
        hoverHex.Text=hoverColor is ColorRgba c?PixelProbe.Hex(c):"—";
        hoverSwatch.Fill=hoverColor is ColorRgba fill?new SolidColorBrush(Color.FromRgb(fill.R,fill.G,fill.B)):Brushes.Transparent;
    }
    private static string ToolGlyph(AnnotationKind kind)=>kind switch {AnnotationKind.Blur=>"blur",AnnotationKind.Highlight=>"highlight",AnnotationKind.Spotlight=>"spotlight",
        AnnotationKind.Step=>"step",AnnotationKind.Ellipse=>"ellipse",AnnotationKind.Line=>"line",AnnotationKind.Magnifier=>"lens",_=>"rectangle"};
    private static string ToolTipOf(AnnotationKind kind)=>kind switch {AnnotationKind.Blur=>"흐림 · B",AnnotationKind.Highlight=>"형광펜 · H",AnnotationKind.Spotlight=>"Spotlight · S",
        AnnotationKind.Step=>"번호 / 포인터 · N",AnnotationKind.Ellipse=>"타원 · O",AnnotationKind.Line=>"선 · L",AnnotationKind.Magnifier=>"돋보기 · G",_=>ToolName(kind)};
    /// <summary>Test hook: lays the toolbar out for a given width (NaN: its real width), independent of how wide the test machine's screen lets the window grow.</summary>
    internal void LayoutToolbar(double toolbarWidth)=>layoutTools(toolbarWidth);
    private bool IsFolded(AnnotationKind kind)=>toolButtons.Any(x=>x.Kind==kind && x.Button!=moreToolSlot && x.Button.Visibility==Visibility.Collapsed);
    /// <summary>A tool picked from ··· takes the slot before ··· like the reference toolbar.</summary>
    private void ShowInMoreSlot(AnnotationKind kind)
    {
        var index=toolButtons.FindIndex(x=>x.Button==moreToolSlot);if(index<0 || toolButtons[index].Kind==kind)return;
        toolButtons[index]=(kind,moreToolSlot);
        var icon=Ui.Icon(ToolGlyph(kind));moreToolSlot.Content=icon;Ui.BindIcon(icon,moreToolSlot);moreToolSlot.ToolTip=ToolTipOf(kind);
        System.Windows.Automation.AutomationProperties.SetName(moreToolSlot,ToolTipOf(kind).Split('·')[0].Trim());
    }

    /// <summary>Test hook: the backdrop preview's size, which must equal the image plus the padding on each side.</summary>
    internal Size BackdropFrameSize=>new(backdropFrame.ActualWidth,backdropFrame.ActualHeight);
    internal double SurfaceZoom=>surface.Zoom;
    internal void SetBackdropForTest(Backdrop backdrop)=>document.SetBackdrop(backdrop);
    private void SyncStage(){stage.Width=surface.Width;stage.Height=surface.Height;SyncBackdrop();}
    /// <summary>Live backdrop preview around the canvas, scaled with zoom. Export uses <see cref="BackdropRenderer"/> with the same values.</summary>
    private void SyncBackdrop()
    {
        var b=document.Backdrop;var z=surface.Zoom;
        if(backdropButton!=null){if(b.Enabled)backdropButton.SetResourceReference(BackgroundProperty,"SelectedToolBrush");else backdropButton.ClearValue(BackgroundProperty);}
        if(!b.Enabled){backdropFrame.Padding=new Thickness(0);backdropFrame.Background=null;backdropShadow.Visibility=Visibility.Collapsed;surface.Clip=null;return;}
        backdropFrame.Padding=new Thickness(b.PaddingPixels*z);
        backdropFrame.Background=b.Fill==BackdropFill.Transparent?CheckerBrush():BackdropRenderer.Fill(b,BackdropRenderer.BlurSource(source,document.Crop));
        var radius=BackdropRenderer.Radius(b,document.Crop.Width,document.Crop.Height)*z;
        surface.Clip=radius>0?new RectangleGeometry(new Rect(0,0,surface.Width,surface.Height),radius,radius):null;
        backdropShadow.Visibility=b.Shadow>0?Visibility.Visible:Visibility.Collapsed;
        backdropShadow.Width=surface.Width;backdropShadow.Height=surface.Height;backdropShadow.CornerRadius=new CornerRadius(radius);
        backdropShadow.RenderTransform=new TranslateTransform(0,BackdropRenderer.ShadowOffset(b)*z);backdropShadow.Opacity=BackdropRenderer.ShadowOpacity(b);
        backdropShadow.Effect=new System.Windows.Media.Effects.BlurEffect{Radius=BackdropRenderer.ShadowBlur(b)*z};
    }
    private static Brush? checker;
    private static Brush CheckerBrush()
    {
        if(checker!=null)return checker;
        var group=new DrawingGroup();using(var dc=group.Open()){dc.DrawRectangle(Brushes.White,null,new Rect(0,0,16,16));dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(220,224,230)),null,new Rect(0,0,8,8));dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(220,224,230)),null,new Rect(8,8,8,8));}
        checker=new DrawingBrush(group){TileMode=TileMode.Tile,Viewport=new Rect(0,0,16,16),ViewportUnits=BrushMappingMode.Absolute};checker.Freeze();return checker;
    }
    /// <summary>Backdrop panel: on/off, gradient swatches, transparent/solid, padding, corner radius and shadow sliders. Each change is undoable.</summary>
    private readonly Border backdropPanel=new() {Width=276,Visibility=Visibility.Collapsed,BorderThickness=new Thickness(0,0,1,0)};
    private Backdrop? shownBackdrop;
    internal bool BackdropPanelShown=>backdropPanel.Visibility==Visibility.Visible;
    internal double BackdropPanelWidth=>backdropPanel.ActualWidth;
    /// <summary>Opens or closes the panel left of the image. It stays open while editing, so the result is always in view next to its settings.</summary>
    internal void ToggleBackdropPanel()
    {
        if(!FinishTextEdit(true))return;document.EndEdit();
        if(BackdropPanelShown){backdropPanel.Visibility=Visibility.Collapsed;FocusEditing();return;}
        BuildBackdropPanel();backdropPanel.Visibility=Visibility.Visible;
    }
    private void BuildBackdropPanel()
    {
        shownBackdrop=document.Backdrop;
        var panel=new StackPanel {Margin=new Thickness(12,10,12,12)};
        var header=new DockPanel {Margin=new Thickness(0,0,0,10)};
        var close=ToolButton(header,"close","배경 패널 닫기",ToggleBackdropPanel);close.Height=28;close.Width=28;close.Padding=new Thickness(6);header.Children.Remove(close);DockPanel.SetDock(close,Dock.Right);header.Children.Add(close);
        var enabled=new CheckBox {Content="사용",IsChecked=document.Backdrop.Enabled,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,0,6,0)};System.Windows.Automation.AutomationProperties.SetName(enabled,"배경 사용");
        DockPanel.SetDock(enabled,Dock.Right);header.Children.Add(enabled);
        header.Children.Add(new TextBlock {Text="배경 꾸미기",FontWeight=FontWeights.SemiBold,VerticalAlignment=VerticalAlignment.Center});panel.Children.Add(header);
        void Apply(Func<Backdrop,Backdrop> change){try{var next=change(document.Backdrop);shownBackdrop=next;document.SetBackdrop(next);enabled.IsChecked=next.Enabled;}catch(Exception error) when(error is ArgumentException or InvalidOperationException){status.Text=error.Message;}}
        enabled.Click+=(_,_)=>Apply(b=>b with {Enabled=enabled.IsChecked==true});
        TextBlock Section(string text){var label=new TextBlock {Text=text,FontSize=11,Margin=new Thickness(0,10,0,4)};label.SetResourceReference(TextBlock.ForegroundProperty,"MutedBrush");panel.Children.Add(label);return label;}
        Button Swatch(Panel into,Brush fill,string name,bool current,Func<Backdrop,Backdrop> change)
        {
            var face=new Border {Background=fill,CornerRadius=new CornerRadius(6),Width=26,Height=26,BorderThickness=new Thickness(current?2:0)};
            face.SetResourceReference(Border.BorderBrushProperty,"AccentBrush");
            var button=new Button {Width=34,Height=34,Margin=new Thickness(2),Padding=new Thickness(0),ToolTip=name,Content=face};
            System.Windows.Automation.AutomationProperties.SetName(button,"배경 "+name);
            button.Click+=(_,_)=>{Apply(b=>change(b) with {Enabled=true});BuildBackdropPanel();};into.Children.Add(button);return button;
        }
        var current=document.Backdrop;
        var swatches=new WrapPanel();panel.Children.Add(swatches);
        for(int i=0;i<Backdrop.PresetCount;i++) {
            var index=i;var preset=BackdropRenderer.Presets[i];
            var brush=new LinearGradientBrush(preset.From,preset.To,new Point(0,0),new Point(1,1));brush.Freeze();
            Swatch(swatches,brush,preset.Name,current.Enabled && current.Fill==BackdropFill.Gradient && current.Preset==index,b=>b with {Fill=BackdropFill.Gradient,Preset=index});
        }
        Swatch(swatches,CheckerBrush(),"투명",current.Enabled && current.Fill==BackdropFill.Transparent,b=>b with {Fill=BackdropFill.Transparent});
        Swatch(swatches,BackdropRenderer.Fill(new Backdrop(Fill:BackdropFill.Blurred),source),"흐린 이미지",current.Enabled && current.Fill==BackdropFill.Blurred,b=>b with {Fill=BackdropFill.Blurred});
        Swatch(swatches,new SolidColorBrush(Color.FromRgb(surface.Ink.R,surface.Ink.G,surface.Ink.B)),"현재 색 단색",current.Enabled && current.Fill==BackdropFill.Solid,b=>b with {Fill=BackdropFill.Solid,Color=surface.Ink with {A=255}});
        void SliderRow(string label,double min,double max,Func<Backdrop,double> read,Func<Backdrop,double,Backdrop> write,string format)
        {
            var row=new DockPanel {Margin=new Thickness(0,4,0,4)};
            var value=new TextBlock {Width=36,TextAlignment=TextAlignment.Right,VerticalAlignment=VerticalAlignment.Center};value.SetResourceReference(TextBlock.ForegroundProperty,"MutedBrush");DockPanel.SetDock(value,Dock.Right);row.Children.Add(value);
            var name=new TextBlock {Text=label,Width=48,VerticalAlignment=VerticalAlignment.Center};DockPanel.SetDock(name,Dock.Left);row.Children.Add(name);
            var slider=new Slider {Minimum=min,Maximum=max,Value=read(document.Backdrop),VerticalAlignment=VerticalAlignment.Center};System.Windows.Automation.AutomationProperties.SetName(slider,"배경 "+label);
            row.Children.Add(slider);value.Text=read(document.Backdrop).ToString(format);
            slider.AddHandler(Thumb.DragStartedEvent,new DragStartedEventHandler((_,_)=>document.BeginEdit()));
            slider.AddHandler(Thumb.DragCompletedEvent,new DragCompletedEventHandler((_,_)=>document.EndEdit()));
            slider.ValueChanged+=(_,_)=>{value.Text=slider.Value.ToString(format);Apply(b=>write(b,slider.Value) with {Enabled=true});};
            panel.Children.Add(row);
        }
        Section("모양");
        SliderRow("여백",0,200,b=>b.Padding,(b,v)=>b with {Padding=Math.Round(v)},"0");
        SliderRow("둥글기",0,60,b=>b.CornerRadius,(b,v)=>b with {CornerRadius=Math.Round(v)},"0");
        SliderRow("그림자",0,1,b=>b.Shadow,(b,v)=>b with {Shadow=Math.Round(v,2)},"0.00");
        Section("이미지 안쪽");
        var balance=new Button {Content="여백 균형 맞추기",Margin=new Thickness(0,2,0,2),Padding=new Thickness(8,5,8,5),ToolTip="이미지 안의 단색 여백을 위아래·좌우 같게 잘라 내용을 가운데에 둡니다 · Ctrl+Z로 되돌리기"};
        balance.Click+=(_,_)=>{status.Text=surface.BalanceContent()?"여백을 맞췄습니다 · Ctrl+Z로 되돌리기":"맞출 단색 여백이 없습니다.";};panel.Children.Add(balance);
        Section("내 스타일 · 오른쪽 클릭으로 삭제");
        var saved=new WrapPanel();panel.Children.Add(saved);
        foreach(var style in BackdropStyles.Styles) {
            var fill=style.Fill==BackdropFill.Transparent?CheckerBrush():BackdropRenderer.Fill(style,source);
            var button=Swatch(saved,fill,$"여백 {style.Padding:0} · 둥글기 {style.CornerRadius:0} · 그림자 {style.Shadow:0.00}",current.Enabled && current==style with {Enabled=true},_=>style);
            button.MouseRightButtonUp+=(_,_)=>{BackdropStyles.Remove(style);BuildBackdropPanel();};
        }
        var keep=new Button {Content="현재 스타일 저장",Margin=new Thickness(0,4,0,2),Padding=new Thickness(8,5,8,5),IsEnabled=document.Backdrop.Enabled,ToolTip=$"다른 캡처에서도 쓸 수 있게 저장합니다 · 최대 {BackdropStyles.Limit}개"};
        keep.Click+=(_,_)=>{BackdropStyles.Add(document.Backdrop);BuildBackdropPanel();};panel.Children.Add(keep);
        var note=new TextBlock {Text="복사·저장·고정에 그대로 포함됩니다",FontSize=11,Margin=new Thickness(0,12,0,0),TextWrapping=TextWrapping.Wrap};note.SetResourceReference(TextBlock.ForegroundProperty,"MutedBrush");panel.Children.Add(note);
        backdropPanel.Child=new ScrollViewer {Content=panel,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
    }
    internal void PanDragAt(Point cursor)
    {
        if(!surface.IsDragging)return;
        double Edge(double p,double size)=>p<28?-Math.Min(24,(28-p)*.6):p>size-28?Math.Min(24,(p-size+28)*.6):0;
        var x=scroll.HorizontalOffset;var y=scroll.VerticalOffset;
        scroll.ScrollToHorizontalOffset(x+Edge(cursor.X,scroll.ActualWidth-SystemParameters.VerticalScrollBarWidth));
        scroll.ScrollToVerticalOffset(y+Edge(cursor.Y,scroll.ActualHeight-SystemParameters.HorizontalScrollBarHeight));
        scroll.UpdateLayout();
        if(scroll.HorizontalOffset!=x || scroll.VerticalOffset!=y)
            surface.UpdatePointer(surface.PointerPosition(scroll.TranslatePoint(cursor,surface)),Keyboard.Modifiers);
    }
    // Preset sizes are in display points like the reference app; a 200% capture gets twice the source pixels.
    private double PresetScale=>Math.Max(1,VisualTreeHelper.GetDpi(this).DpiScaleX);
    internal void SetTool(AnnotationKind? kind)
    {
        if(!FinishTextEdit(true))return;document.EndEdit();surface.CancelGesture();surface.ClearCrop();StopColorPick();surface.MeasureTool=false;
        if((surface.Selection?.Kind ?? surface.Tool) is AnnotationKind previous)toolStyles[previous]=(surface.Ink,surface.Thickness,surface.InkStyle);
        if(kind is AnnotationKind next) {
            var first=EditorPresets.For(next)[0];
            var defaults=next is AnnotationKind.Arrow or AnnotationKind.Text or AnnotationKind.Step or AnnotationKind.Rectangle or AnnotationKind.Ellipse or AnnotationKind.Highlight or AnnotationKind.Pen or AnnotationKind.Line or AnnotationKind.Magnifier or AnnotationKind.Spotlight
                ?(first.Color,first.Size*PresetScale,first.Style):(new ColorRgba(240,65,70,255),4d*PresetScale,new AnnotationStyle(Elliptical:next==AnnotationKind.Magnifier));
            var preset=toolStyles.GetValueOrDefault(next,defaults);
            surface.Ink=preset.Item1;surface.Thickness=preset.Item2;surface.InkStyle=preset.Item3;
        }
        if(kind is AnnotationKind folded && IsFolded(folded))ShowInMoreSlot(folded);
        surface.Tool=kind;surface.Selected=null;surface.UpdateHover(new(-100,-100));surface.Focus();SyncInspector();
        status.Text=kind is null?"객체 선택·이동 · 빈 곳 드래그로 범위 지정 · Alt+드래그 복제 · Delete 삭제":"드래그하여 그리기 · 파란 원은 꼬리 · 마름모는 곡률/모서리 · Shift 각도/비율 · Esc 선택 모드";
    }
    // ---- eyedropper and contrast -----------------------------------------------------------
    private BitmapSource? pickCache;
    private Popup? colorPopup;
    private ColorRgba pickForeground=new(0,0,0),pickBackground=new(255,255,255);
    private StackPanel? colorPanel;
    private void StartMeasure()
    {
        SetTool(null);if(textEditor!=null)return;
        surface.MeasureTool=true;surface.Cursor=Cursors.Cross;
        status.Text="포인터 아래 같은 색 범위의 길이를 표시합니다 · 클릭: 크기 복사 · 저장 결과에 포함되지 않습니다 · Esc 종료";
    }
    /// <summary>Same-colour span through a point of the composited image, in image coordinates, with its right and bottom edges exclusive.</summary>
    internal (int Left,int Right,int Top,int Bottom,int X,int Y)? MeasureSpan(PointD at)
    {
        pickCache??=ImageRenderer.Render(source,document);
        int originX=(int)Math.Floor(document.Crop.X),originY=(int)Math.Floor(document.Crop.Y);
        int x=(int)Math.Floor(at.X)-originX,y=(int)Math.Floor(at.Y)-originY,width=pickCache.PixelWidth,height=pickCache.PixelHeight;
        if(x<0 || y<0 || x>=width || y>=height)return null;
        var row=new byte[width*4];pickCache.CopyPixels(new Int32Rect(0,y,width,1),row,width*4,0);
        var column=new byte[height*4];pickCache.CopyPixels(new Int32Rect(x,0,1,height),column,4,0);
        var across=PixelProbe.Run(row,x,MeasureTolerance);var along=PixelProbe.Run(column,y,MeasureTolerance);
        return (originX+x-across.Before,originX+x+across.After+1,originY+y-along.Before,originY+y+along.After+1,originX+x,originY+y);
    }
    private const int MeasureTolerance=12;
    private void ShowSizePopup(Button anchor)
    {
        var pad=2*document.Backdrop.PaddingPixels;double baseWidth=document.Crop.Width+pad,baseHeight=document.Crop.Height+pad;
        var popup=new Popup {PlacementTarget=anchor,Placement=PlacementMode.Top,StaysOpen=false,AllowsTransparency=true};
        var panel=new StackPanel {Width=250};popup.Child=PopupFrame(panel,10);
        void Apply(double scale){if(!FinishTextEdit(true))return;document.SetExportScale(scale);popup.IsOpen=false;}
        var presets=new WrapPanel();panel.Children.Add(presets);
        foreach(var (label,value) in new[]{("25%",.25),("33%",1/3d),("50%",.5),("75%",.75),("100%",1d),("200%",2d),("400%",4d)}) {
            var choice=new Button {Content=label,Margin=new Thickness(2),Padding=new Thickness(8,4,8,4),Style=(Style)Application.Current.FindResource("EditorIconButton")};var scale=value;
            if(Math.Abs(document.ExportScale-value)<1e-6)choice.SetResourceReference(BackgroundProperty,"SelectedToolBrush");
            choice.Click+=(_,_)=>Apply(scale);presets.Children.Add(choice);
        }
        var row=new StackPanel {Orientation=Orientation.Horizontal,Margin=new Thickness(2,8,2,2)};panel.Children.Add(row);
        TextBox Field(double side,string name){var box=new TextBox {Text=$"{Math.Round(side*document.ExportScale):0}",Width=70,VerticalContentAlignment=VerticalAlignment.Center,ToolTip=name+" 픽셀 · Enter 적용 · 비율 유지"};System.Windows.Automation.AutomationProperties.SetName(box,name+" 픽셀");return box;}
        var widthBox=Field(baseWidth,"가로");var heightBox=Field(baseHeight,"세로");
        void Bind(TextBox box,double side)=>box.KeyDown+=(_,e)=>{
            if(e.Key!=Key.Enter)return;e.Handled=true;
            if(int.TryParse(box.Text,out var target) && ExportSizing.ScaleFor(target,side) is double scale)Apply(scale);
            else box.ToolTip=$"{Math.Ceiling(side*ExportSizing.MinScale):0}–{Math.Floor(side*ExportSizing.MaxScale):0} 픽셀 사이로 입력하세요.";
        };
        Bind(widthBox,baseWidth);Bind(heightBox,baseHeight);
        row.Children.Add(widthBox);row.Children.Add(new TextBlock {Text=" × ",VerticalAlignment=VerticalAlignment.Center});row.Children.Add(heightBox);row.Children.Add(new TextBlock {Text=" px",VerticalAlignment=VerticalAlignment.Center});
        popup.IsOpen=true;
    }
    private void StartColorPick()
    {
        SetTool(null);if(textEditor!=null)return;
        surface.PickColorTool=true;surface.Cursor=Cursors.Cross;
        colorPanel=new StackPanel {Width=290};
        colorPopup=new Popup {PlacementTarget=dimensions,Placement=PlacementMode.Bottom,StaysOpen=true,AllowsTransparency=true,
            Child=PopupFrame(colorPanel,10)};
        RenderColorPanel();colorPopup.IsOpen=true;
        status.Text="클릭: 전경색(HEX 복사) · Shift+클릭: 배경색 · 두 색의 대비를 바로 계산합니다 · Esc 종료";
    }
    private void StopColorPick(){surface.PickColorTool=false;if(colorPopup!=null){colorPopup.IsOpen=false;colorPopup=null;}}
    /// <summary>Samples the composited (annotated) image so the colour matches what will be exported.</summary>
    internal ColorRgba? SampleColor(PointD at)
    {
        pickCache??=ImageRenderer.Render(source,document);
        int x=(int)Math.Floor(at.X)-(int)Math.Floor(document.Crop.X),y=(int)Math.Floor(at.Y)-(int)Math.Floor(document.Crop.Y);
        if(x<0 || y<0 || x>=pickCache.PixelWidth || y>=pickCache.PixelHeight)return null;
        var px=new byte[4];pickCache.CopyPixels(new Int32Rect(x,y,1,1),px,4,0);
        return new ColorRgba(px[2],px[1],px[0]);
    }
    private void PickColor(PointD at,ModifierKeys modifiers)
    {
        if(SampleColor(at) is not ColorRgba color)return;
        if(modifiers.HasFlag(ModifierKeys.Shift))pickBackground=color;else pickForeground=color;
        var hex=PixelProbe.Hex(color);
        try{Clipboard.SetText(hex);status.Text=$"{hex} 복사됨 · 대비 {ColorMath.WcagRatio(pickForeground,pickBackground):0.00}:1";}
        catch(System.Runtime.InteropServices.ExternalException){status.Text=hex+" · 다른 앱이 클립보드를 사용 중입니다";}
        RenderColorPanel();
    }
    private void RenderColorPanel()
    {
        if(colorPanel==null)return;colorPanel.Children.Clear();
        var header=new DockPanel {Margin=new Thickness(0,0,0,8)};
        var close=new Button {Content="닫기",Padding=new Thickness(8,2,8,2),FontSize=11};close.Click+=(_,_)=>SetTool(null);DockPanel.SetDock(close,Dock.Right);header.Children.Add(close);
        header.Children.Add(new TextBlock {Text="스포이트 · 대비 검사",FontWeight=FontWeights.SemiBold,VerticalAlignment=VerticalAlignment.Center});colorPanel.Children.Add(header);
        void ColorRow(string label,ColorRgba color)
        {
            var row=new DockPanel {Margin=new Thickness(0,2,0,6)};
            var swatch=new Border {Width=28,Height=28,CornerRadius=new CornerRadius(6),BorderBrush=Ui.Line,BorderThickness=new Thickness(1),Background=new SolidColorBrush(Color.FromRgb(color.R,color.G,color.B)),Margin=new Thickness(0,0,10,0)};
            DockPanel.SetDock(swatch,Dock.Left);row.Children.Add(swatch);
            var formats=new WrapPanel();
            foreach(var text in new[]{PixelProbe.Hex(color),PixelProbe.Rgb(color),ColorMath.Hsl(color),ColorMath.OklchText(color)}) {
                var value=text;var b=new Button {Content=value,FontSize=11,Padding=new Thickness(6,2,6,2),Margin=new Thickness(0,0,4,4),ToolTip="클릭하여 복사"};
                System.Windows.Automation.AutomationProperties.SetName(b,label+" "+value);
                b.Click+=(_,_)=>{try{Clipboard.SetText(value);status.Text=value+" 복사됨";}catch(System.Runtime.InteropServices.ExternalException){status.Text="다른 앱이 클립보드를 사용 중입니다";}};formats.Children.Add(b);
            }
            var stack=new StackPanel();stack.Children.Add(new TextBlock {Text=label,FontSize=11,Foreground=Ui.Brush("MutedBrush"),Margin=new Thickness(0,0,0,3)});stack.Children.Add(formats);row.Children.Add(stack);
            colorPanel.Children.Add(row);
        }
        ColorRow("전경 · 클릭",pickForeground);ColorRow("배경 · Shift+클릭",pickBackground);
        var ratio=ColorMath.WcagRatio(pickForeground,pickBackground);var lc=ColorMath.ApcaLc(pickForeground,pickBackground);
        colorPanel.Children.Add(new TextBlock {Text=$"WCAG 2  {ratio:0.00}:1 · {ColorMath.WcagLevel(ratio)}",FontWeight=FontWeights.SemiBold,Margin=new Thickness(0,4,0,2)});
        colorPanel.Children.Add(new TextBlock {Text=$"APCA  Lc {lc:0.0} · 본문 권장 |Lc| ≥ 75, 큰 글자 ≥ 60",FontSize=12});
        var swap=new Button {Content="전경·배경 바꾸기",FontSize=11,Padding=new Thickness(8,2,8,2),Margin=new Thickness(0,8,0,0),HorizontalAlignment=HorizontalAlignment.Left};
        swap.Click+=(_,_)=>{(pickForeground,pickBackground)=(pickBackground,pickForeground);RenderColorPanel();};colorPanel.Children.Add(swap);
    }
    /// <summary>Test hook: the same path as a click in eyedropper mode.</summary>
    internal (ColorRgba Foreground,ColorRgba Background,bool Active) PickState=>(pickForeground,pickBackground,surface.PickColorTool);
    internal void SimulatePick(PointD at,bool background){if(!surface.PickColorTool)StartColorPick();PickColor(at,background?ModifierKeys.Shift:ModifierKeys.None);}
    private void StartCrop(){SetTool(null);if(textEditor!=null)return;surface.CropTool=true;SyncInspector();status.Text="범위 선택·재조정 → Enter 적용 · Esc 취소 · Shift 정사각형";}
    private void SyncInspector()
    {
        if(syncingControls)return;
        // While typing the panel shows the text being typed; changes go to it instead of the document, so Esc still discards them.
        var typing=textEditor!=null?editingText:null;
        var a=typing==null?surface.Selection:null;
        inspector.Visibility=typing!=null || a!=null || surface.Tool!=null || surface.CropTool?Visibility.Visible:Visibility.Collapsed;
        if((typing ?? a) is Annotation shown){surface.Ink=shown.Color;surface.Thickness=shown.Thickness;surface.InkStyle=shown.Appearance;}
        foreach(var (kind,button) in toolButtons) {if(kind==surface.Tool && !surface.CropTool)button.SetResourceReference(BackgroundProperty,"SelectedToolBrush");else button.Background=Brushes.Transparent;}
        // Preserve mouse drags, wheel turns and keyboard adjustment of the active control: rebuilding would pull it out from under the pointer or caret.
        if(Mouse.Captured is Thumb || wheelEditing)return;
        if(Keyboard.FocusedElement is FrameworkElement focused && focused is Slider or TextBox && focused.IsDescendantOf(inspector))return;
        propertyRow.Children.Clear();propertyDetails.Children.Clear();
        if(typing==null && a==null && surface.Tool==null){inspector.Visibility=Visibility.Collapsed;return;}
        var collapse=ToolButton(propertyRow,inspectorCollapsed?"next":"previous",inspectorCollapsed?"속성 패널 펼치기":"속성 패널 접기",()=>{inspectorCollapsed=!inspectorCollapsed;SyncInspector();});
        collapse.MinWidth=24;collapse.Height=32;collapse.FontSize=16;
        if(inspectorCollapsed){detailsFrame.Visibility=Visibility.Collapsed;return;}
        var ink=EditorTheme.Ink(this);var icon=new ColorRgba(ink.R,ink.G,ink.B);
        syncingControls=true;
        try {
            var kind=(typing?.Kind ?? a?.Kind ?? surface.Tool)!.Value;
            // Row: the controls each tool is adjusted with most. Details (···): fine-tuning that is set once and left alone.
            if(kind is AnnotationKind.Arrow or AnnotationKind.Text or AnnotationKind.Step or AnnotationKind.Rectangle or AnnotationKind.Ellipse or AnnotationKind.Highlight or AnnotationKind.Pen or AnnotationKind.Line) {
                Button? presets=null;
                presets=ToolButton(propertyRow,"spark","스타일 프리셋 · 완성된 스타일을 미리 보고 한 번에 적용",()=>ShowPresets(presets!,kind));
                presets.Height=32;presets.MinWidth=32;presets.FontSize=17;
            }
            if(kind is not (AnnotationKind.Image or AnnotationKind.Blur or AnnotationKind.Pixelate)) {
                var dot=new System.Windows.Shapes.Ellipse {Width=20,Height=20,Fill=ImageRenderer.BrushOf(surface.Ink with {A=255}),StrokeThickness=1.5};dot.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,"HandleBorderBrush");
                var color=new Button {Content=dot,ToolTip="색상 / 직접 HEX 입력",Width=32,Height=32,Padding=new Thickness(0),Margin=new Thickness(1,0,1,0),Style=(Style)Application.Current.FindResource("EditorIconButton")};
                System.Windows.Automation.AutomationProperties.SetName(color,"색상 / 직접 HEX 입력");
                color.Click+=(_,_)=>ShowColors(color);propertyRow.Children.Add(color);
            }
            if(kind is not AnnotationKind.Image) {
                var sizeLabel=kind switch {AnnotationKind.Blur or AnnotationKind.Pixelate=>"효과 강도",AnnotationKind.Text=>"글자 크기",AnnotationKind.Step=>"번호 크기",AnnotationKind.Magnifier or AnnotationKind.Spotlight=>"테두리 굵기",_=>"굵기"};
                var slider=new Slider {Style=(Style)Application.Current.FindResource("WedgeSlider"),Width=80,Minimum=1,Maximum=20,Value=surface.Thickness,Margin=new Thickness(4,0,2,0),VerticalAlignment=VerticalAlignment.Center,ToolTip=$"{sizeLabel} · 마우스 휠로 조절 (Shift 5칸)"};
                System.Windows.Automation.AutomationProperties.SetName(slider,"크기 / 굵기 / 효과 강도");
                propertyRow.Children.Add(slider);propertyRow.Children.Add(NumericField(slider,sizeLabel,1));
                Wire(slider,1,value=>surface.Thickness=value);
            }
            var style=surface.InkStyle;
            switch(kind) {
            case AnnotationKind.Arrow:
                Divider(propertyRow);
                foreach(var (label,head) in new[]{("리본 화살표",ArrowHead.Filled),("열린 화살표",ArrowHead.Open),("가는 화살표",ArrowHead.Simple),("양방향",ArrowHead.Double)}) {
                    var headStyle=style with {ArrowHead=head};var group=new DrawingGroup();
                    using(var dc=group.Open())ImageRenderer.PaintAnnotation(dc,source,new Annotation(Guid.Parse("a25323c7-bb59-4ef2-aacb-3cb304ef3011"),AnnotationKind.Arrow,new(3,14),new(35,14),icon,1.6,Style:headStyle));
                    Segment(group,label,head==style.ArrowHead,()=>surface.InkStyle=headStyle);
                }
                if(style.ArrowHead==ArrowHead.Filled) {
                    // One button steps through the filled silhouettes; its icon shows the current one.
                    var group=new DrawingGroup();
                    using(var dc=group.Open())ImageRenderer.PaintAnnotation(dc,source,new Annotation(Guid.Parse("a25323c7-bb59-4ef2-aacb-3cb304ef3011"),AnnotationKind.Arrow,new(3,14),new(35,14),icon,1.6,Style:style));
                    Divider(propertyRow);
                    Segment(group,"화살표 모양 바꾸기",false,()=>surface.InkStyle=surface.InkStyle with {RibbonStyle=(RibbonStyle)(((int)surface.InkStyle.RibbonStyle+1)%Enum.GetValues<RibbonStyle>().Length)});
                }
                if(a!=null){var reverse=ToolButton(propertyRow,"swap","시작점과 끝점 반전",()=>surface.ChangeSelected(x=>x with {Start=x.End,End=x.Start}));reverse.Height=32;reverse.MinWidth=32;reverse.FontSize=17;}
                break;
            case AnnotationKind.Rectangle or AnnotationKind.Ellipse: {
                // The reference panel's four fills: rounded outline, outline, hatched, solid. Ellipses swap the rounded outline for translucent.
                var oval=kind==AnnotationKind.Ellipse;
                var rounded=style.CornerRadius>0?style.CornerRadius:Math.Max(1,EditorPresets.For(AnnotationKind.Rectangle)[0].Style.CornerRadius);
                Divider(propertyRow);
                if(oval)Segment(FillIcon(ShapeFill.Translucent,true,icon),"반투명 채움",style.Fill==ShapeFill.Translucent,()=>surface.InkStyle=surface.InkStyle with {Fill=ShapeFill.Translucent});
                else Segment(FillIcon(ShapeFill.Outline,false,icon),"둥근 테두리",style.Fill==ShapeFill.Outline && style.CornerRadius>0,()=>surface.InkStyle=surface.InkStyle with {Fill=ShapeFill.Outline,CornerRadius=rounded});
                Segment(FillIcon(ShapeFill.Outline,oval,icon,square:!oval),"테두리",style.Fill==ShapeFill.Outline && (oval || style.CornerRadius==0),()=>surface.InkStyle=oval?surface.InkStyle with {Fill=ShapeFill.Outline}:surface.InkStyle with {Fill=ShapeFill.Outline,CornerRadius=0});
                Segment(FillIcon(ShapeFill.Hatched,oval,icon),"사선 채움",style.Fill==ShapeFill.Hatched,()=>surface.InkStyle=surface.InkStyle with {Fill=ShapeFill.Hatched});
                Segment(FillIcon(ShapeFill.Solid,oval,icon),"단색 채움",style.Fill==ShapeFill.Solid,()=>surface.InkStyle=surface.InkStyle with {Fill=ShapeFill.Solid});
                Divider(propertyRow);
                IconToggle(FillIcon(ShapeFill.Outline,oval,icon,bubble:true),"말꼬리",style.ShapeTail,"말꼬리 · 말풍선처럼 꼬리를 붙입니다 · 파란 원을 드래그해 방향·길이 조절",on=>surface.InkStyle=surface.InkStyle with {ShapeTail=on});
                var finish=Options();Chip(finish,"손그림",style.Sketch,"살짝 휘어진 선과 부드러운 모서리",on=>surface.InkStyle=surface.InkStyle with {Sketch=on});
                if(!oval)Chip(finish,"반투명 채움",style.Fill==ShapeFill.Translucent,"테두리 색으로 안쪽을 옅게 채웁니다",on=>surface.InkStyle=surface.InkStyle with {Fill=on?ShapeFill.Translucent:ShapeFill.Outline});
                DetailRow("마감",finish);
                if(!oval)ValueSlider("모서리 둥글기 · 민트색 마름모로도 조절",0,48,style.CornerRadius,2,"",value=>surface.InkStyle=surface.InkStyle with {CornerRadius=value});
                if(style.ShapeTail)ValueSlider("말꼬리 너비",8,64,style.TailWidth,2,"",value=>surface.InkStyle=surface.InkStyle with {TailWidth=value});
                break;
            }
            case AnnotationKind.Text: {
                Divider(propertyRow);
                Segment(IconDrawing("text",icon),"글자만",!style.Bubble,()=>ChangeTextStyle(s=>s with {Bubble=false,ShowTail=false}));
                Segment(FillIcon(ShapeFill.Solid,false,icon),"배경 있는 글자",style.Bubble && !style.ShowTail,()=>ChangeTextStyle(s=>s with {Bubble=true,ShowTail=false}));
                Segment(FillIcon(ShapeFill.Solid,false,icon,bubble:true),"말풍선 · 말꼬리 있음",style.Bubble && style.ShowTail,()=>ChangeTextStyle(s=>s with {Bubble=true,ShowTail=true}));
                Divider(propertyRow);
                var font=new ComboBox {Width=132,Height=30,MinHeight=30,Margin=new Thickness(2,0,4,0),VerticalAlignment=VerticalAlignment.Center,ToolTip="글꼴"};
                System.Windows.Automation.AutomationProperties.SetName(font,"글꼴");
                font.Items.Add($"기본 ({TextFonts.DefaultName})");foreach(var name in TextFonts.Installed)font.Items.Add(name);
                var chosen=style.FontFamily;font.SelectedIndex=chosen is null?0:Math.Max(0,font.Items.IndexOf(chosen));
                font.SelectionChanged+=(_,_)=>{if(syncingControls)return;ChangeTextStyle(s=>s with {FontFamily=font.SelectedIndex<=0?null:(string)font.SelectedItem});surface.ApplyStyle();};
                propertyRow.Children.Add(font);
                Segment(IconDrawing("bold",icon),"굵게 · Ctrl+B",style.Bold,()=>ChangeTextStyle(s=>s with {Bold=!s.Bold}));
                Segment(IconDrawing("italic",icon),"기울임 · Ctrl+I",style.Italic,()=>ChangeTextStyle(s=>s with {Italic=!s.Italic}));
                Segment(IconDrawing("underline",icon),"밑줄 · Ctrl+U",style.Underline,()=>ChangeTextStyle(s=>s with {Underline=!s.Underline}));
                if(!style.Bubble)Segment(IconDrawing("outline",icon),"외곽선",style.Outlined,()=>ChangeTextStyle(s=>s with {Outlined=!s.Outlined}));
                var aligns=Options();
                foreach(var (label,align) in new[]{("왼쪽 정렬",TextAlign.Left),("가운데 정렬",TextAlign.Center),("오른쪽 정렬",TextAlign.Right)})
                    Segment(IconDrawing(align switch{TextAlign.Center=>"align-center",TextAlign.Right=>"align-right",_=>"align-left"},icon),label,style.Align==align,()=>ChangeTextStyle(s=>s with {Align=align}),aligns);
                DetailRow("정렬",aligns);
                if(style.Bubble)ValueSlider("모서리 둥글기",0,48,style.CornerRadius,2,"",value=>surface.InkStyle=surface.InkStyle with {CornerRadius=value});
                if(AnnotationGeometry.HasTail(a ?? new Annotation(Guid.NewGuid(),kind,new(0,0),new(80,40),surface.Ink,Style:style)))
                    ValueSlider("말꼬리 너비",8,64,style.TailWidth,2,"",value=>surface.InkStyle=surface.InkStyle with {TailWidth=value});
                if(a!=null){var edit=new Button {Content="글자 편집",ToolTip="더블클릭으로도 편집합니다",Padding=new Thickness(12,0,12,0),Height=28,FontSize=12};edit.Click+=(_,_)=>BeginTextEdit(a,false);DetailRow("내용",edit);}
                break;
            }
            case AnnotationKind.Step:
                Divider(propertyRow);
                if(a!=null)StepNumberField(a);
                IconToggle(IconDrawing("arrow",icon),"포인터",style.ShowTail,"포인터 · 번호에 방향 꼬리를 붙입니다 · 끝 핸들로 방향 조절",on=>surface.InkStyle=surface.InkStyle with {ShowTail=on});
                break;
            case AnnotationKind.Highlight:
                Divider(propertyRow);
                Segment(IconDrawing("highlight",icon),"마커 선",style.HighlightShape==MarkerShape.Line,()=>surface.InkStyle=surface.InkStyle with {HighlightShape=MarkerShape.Line});
                Segment(IconDrawing("pen",icon),"자유 그리기",style.HighlightShape==MarkerShape.Freehand,()=>surface.InkStyle=surface.InkStyle with {HighlightShape=MarkerShape.Freehand});
                Segment(FillIcon(ShapeFill.Translucent,false,icon,square:true),"사각 영역",style.HighlightShape==MarkerShape.Rectangle,()=>surface.InkStyle=surface.InkStyle with {HighlightShape=MarkerShape.Rectangle});
                TextChoice("끝 마감",new[]{"평평한 마감","둥근 마감","손그림 마감"},new[]{"평평","둥글게","손그림"},(int)style.MarkerCap,index=>surface.InkStyle=surface.InkStyle with {MarkerCap=(MarkerCap)index});
                break;
            case AnnotationKind.Magnifier:
                Divider(propertyRow);
                Segment(FillIcon(ShapeFill.Outline,false,icon),"사각 렌즈",!style.Elliptical,()=>surface.InkStyle=surface.InkStyle with {Elliptical=false});
                Segment(FillIcon(ShapeFill.Outline,true,icon),"곡선 렌즈",style.Elliptical,()=>surface.InkStyle=surface.InkStyle with {Elliptical=true});
                Divider(propertyRow);
                RowValue("확대 배율",1,8,style.Magnification,.25,"×",value=>{
                    surface.InkStyle=surface.InkStyle with {Magnification=value};
                    if(surface.Selection is Annotation lens) {var sample=AdvancedDrawing.SampleBounds(lens);surface.ChangeSelected(x=>x with {End=new(x.Start.X+sample.Width*value,x.Start.Y+sample.Height*value),Style=surface.InkStyle});}
                });
                break;
            case AnnotationKind.Spotlight:
                Divider(propertyRow);
                Segment(FillIcon(ShapeFill.Outline,false,icon,square:true),"사각 Spotlight",!style.Elliptical,()=>surface.InkStyle=surface.InkStyle with {Elliptical=false});
                Segment(FillIcon(ShapeFill.Outline,true,icon),"타원 Spotlight",style.Elliptical,()=>surface.InkStyle=surface.InkStyle with {Elliptical=true});
                Divider(propertyRow);
                RowValue("주변 어둡기 · 숫자 1–9",.1,.9,style.Dim,.05,"%",value=>surface.SetSpotlightDim(value));
                break;
            case AnnotationKind.Image:
                RowValue("불투명도 · 이미지 불투명도",.05,1,style.Opacity,.05,"%",value=>surface.InkStyle=surface.InkStyle with {Opacity=value});
                break;
            case AnnotationKind.Blur or AnnotationKind.Pixelate when a!=null:
                Divider(propertyRow);
                var textOnly=new Button {Content="텍스트만 처리",ToolTip="OCR로 찾은 글자 영역만 처리합니다",Height=30,FontSize=12,Padding=new Thickness(12,0,12,0),Margin=new Thickness(2,0,2,0),VerticalAlignment=VerticalAlignment.Center};
                textOnly.Click+=async(_,_)=>{textOnly.IsEnabled=false;try{await ProcessTextOnlyAsync(a);}finally{textOnly.IsEnabled=true;}};propertyRow.Children.Add(textOnly);
                break;
            }
        } finally {syncingControls=false;}
        // Set-and-forget controls stay one click away behind ···; a tool whose row would be empty shows them directly.
        var compact=propertyRow.Children.Count>1;
        if(compact && propertyDetails.Children.Count>0) {
            var more=ToolButton(propertyRow,"more","세부 설정 · 마감·정렬·둥글기·말꼬리 너비",()=>{inspectorExpanded=!inspectorExpanded;SyncInspector();});
            more.Height=32;more.MinWidth=30;more.FontSize=16;if(inspectorExpanded)more.SetResourceReference(BackgroundProperty,"SelectedToolBrush");
            System.Windows.Automation.AutomationProperties.SetName(more,"속성 더 보기");
        }
        detailsFrame.Visibility=propertyDetails.Children.Count>0 && (inspectorExpanded || !compact)?Visibility.Visible:Visibility.Collapsed;
        Button Segment(Drawing drawing,string label,bool selected,Action apply,Panel? target=null) {
            var button=new Button {Content=new Image {Source=new DrawingImage(drawing),Width=24,Height=18,Stretch=Stretch.Uniform},ToolTip=label,Width=32,Height=30,Padding=new Thickness(4),Margin=new Thickness(1,0,1,0),Style=(Style)Application.Current.FindResource("EditorIconButton")};
            if(selected)button.SetResourceReference(BackgroundProperty,"SelectedToolBrush");else button.Background=Brushes.Transparent;
            System.Windows.Automation.AutomationProperties.SetName(button,label.Split('·')[0].Trim());
            button.Click+=(_,_)=>{apply();surface.ApplyStyle();SyncInspector();};(target ?? propertyRow).Children.Add(button);
            return button;
        }
        void Wire(Slider control,double step,Action<double> update) {
            control.AddHandler(Thumb.DragStartedEvent,new DragStartedEventHandler((_,_)=>document.BeginEdit()));
            control.AddHandler(Thumb.DragCompletedEvent,new DragCompletedEventHandler((_,_)=>{document.EndEdit();SyncInspector();}));
            control.ValueChanged+=(_,_)=>{if(syncingControls)return;try{update(control.Value);surface.ApplyStyle();}catch(Exception error) when(error is InvalidOperationException or ArgumentException){wheelIdle?.Stop();wheelEditing=false;document.CancelEdit();status.Text=error.Message;SyncInspector();}};
            WheelAdjust(control,control,step);
        }
        void RowValue(string label,double minimum,double maximum,double value,double step,string unit,Action<double> update) {
            var caption=new TextBlock {Text=label.Split('·')[0].Trim(),FontSize=12,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(4,0,6,0)};caption.SetResourceReference(TextBlock.ForegroundProperty,"MutedBrush");
            var control=new Slider {Minimum=minimum,Maximum=maximum,Value=value,Width=84,VerticalAlignment=VerticalAlignment.Center,ToolTip=label+" · 마우스 휠로 조절"};
            System.Windows.Automation.AutomationProperties.SetName(control,label);
            var group=new StackPanel {Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center};
            group.Children.Add(caption);group.Children.Add(control);group.Children.Add(NumericField(control,label,step,unit));propertyRow.Children.Add(group);
            Wire(control,step,update);WheelAdjust(caption,control,step);
        }
        void ValueSlider(string label,double minimum,double maximum,double value,double step,string unit,Action<double> update) {
            var control=new Slider {Minimum=minimum,Maximum=maximum,Value=value,Width=128,Margin=new Thickness(0,0,6,0),ToolTip=label+" · 마우스 휠로 조절",VerticalAlignment=VerticalAlignment.Center};
            System.Windows.Automation.AutomationProperties.SetName(control,label);
            var row=DetailRow(label.Split('·')[0].Trim(),control,NumericField(control,label.Split('·')[0].Trim(),step,unit));
            Wire(control,step,update);WheelAdjust(row.Children[0],control,step);
        }
        StackPanel DetailRow(string caption,params UIElement[] controls) {
            var row=new StackPanel {Orientation=Orientation.Horizontal,Margin=new Thickness(2,3,2,3)};
            var label=new TextBlock {Text=caption,FontSize=12,Width=82,VerticalAlignment=VerticalAlignment.Center,TextTrimming=TextTrimming.CharacterEllipsis};label.SetResourceReference(TextBlock.ForegroundProperty,"MutedBrush");
            row.Children.Add(label);foreach(var control in controls)row.Children.Add(control);propertyDetails.Children.Add(row);return row;
        }
        StackPanel Options()=>new() {Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center};
        void TextChoice(string caption,string[] names,string[] labels,int selected,Action<int> update) {
            var frame=new Border {BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(8),Padding=new Thickness(2)};frame.SetResourceReference(Border.BorderBrushProperty,"BorderBrush");
            var buttons=Options();frame.Child=buttons;
            for(int i=0;i<labels.Length;i++) {
                var index=i;var button=new Button {Content=labels[i],ToolTip=names[i],Style=(Style)Application.Current.FindResource("InspectorSegment")};
                System.Windows.Automation.AutomationProperties.SetName(button,names[i]);
                if(i==selected){button.SetResourceReference(BackgroundProperty,"SelectedToolBrush");button.FontWeight=FontWeights.SemiBold;}
                button.Click+=(_,_)=>{update(index);surface.ApplyStyle();SyncInspector();};buttons.Children.Add(button);
            }
            DetailRow(caption,frame);
        }
        void Chip(Panel target,string text,bool on,string tip,Action<bool> change) {
            var chip=new CheckBox {Content=text,IsChecked=on,ToolTip=tip,Style=(Style)Application.Current.FindResource("InspectorChip")};
            System.Windows.Automation.AutomationProperties.SetName(chip,text);
            chip.Click+=(_,_)=>{change(chip.IsChecked==true);surface.ApplyStyle();SyncInspector();};target.Children.Add(chip);
        }
        // An on/off option drawn as an icon; Content keeps the option's name for accessibility and lookup.
        void IconToggle(Drawing drawing,string name,bool on,string tip,Action<bool> change) {
            var toggle=new CheckBox {Content=name,Tag=new Image {Source=new DrawingImage(drawing),Width=24,Height=18,Stretch=Stretch.Uniform},IsChecked=on,ToolTip=tip,Style=(Style)Application.Current.FindResource("InspectorIconToggle")};
            System.Windows.Automation.AutomationProperties.SetName(toggle,name);
            toggle.Click+=(_,_)=>{change(toggle.IsChecked==true);surface.ApplyStyle();SyncInspector();};propertyRow.Children.Add(toggle);
        }
        void StepNumberField(Annotation step) {
            int Current()=>int.TryParse(surface.Selection?.Text,out var n)?n:0;
            var value=new TextBox {Text=step.Text,Width=40,Style=(Style)Application.Current.FindResource("InspectorNumber"),ToolTip="번호 0–99 · 휠·↑↓로 바꾸기 · 숫자 입력 후 Enter"};
            System.Windows.Automation.AutomationProperties.SetName(value,"번호");
            void Set(int n){n=Math.Clamp(n,0,99);surface.ChangeSelected(x=>x with {Text=n.ToString()});value.Text=n.ToString();}
            value.GotKeyboardFocus+=(_,_)=>value.SelectAll();
            value.PreviewMouseLeftButtonDown+=(_,e)=>{if(value.IsKeyboardFocusWithin)return;value.Focus();e.Handled=true;};
            value.PreviewKeyDown+=(_,e)=>{
                if(e.Key==Key.Enter){if(int.TryParse(value.Text,out int n) && n is >=0 and <=99){Set(n);surface.Focus();SyncInspector();}else{value.BorderBrush=Brushes.IndianRed;value.SelectAll();}e.Handled=true;}
                else if(e.Key==Key.Escape){value.Text=step.Text;surface.Focus();e.Handled=true;}
                else if(e.Key is Key.Up or Key.Down){Set(Current()+(e.Key==Key.Up?1:-1));value.SelectAll();e.Handled=true;}
            };
            var pending=0;
            value.PreviewMouseWheel+=(_,e)=>{e.Handled=true;pending+=e.Delta;var notches=pending/120;if(notches==0)return;pending-=notches*120;BeginWheelEdit();Set(Current()+notches);};
            propertyRow.Children.Add(value);
        }
    }
    /// <summary>Icon for a fill segment, drawn in the panel's text colour on a 24×18 grid.</summary>
    private static Drawing FillIcon(ShapeFill fill,bool oval,ColorRgba ink,bool square=false,bool bubble=false)
    {
        var brush=new SolidColorBrush(Color.FromRgb(ink.R,ink.G,ink.B));var pen=new Pen(brush,1.8);
        var box=new Rect(3,2,18,13);
        Geometry shape=oval?new EllipseGeometry(box):square?new RectangleGeometry(box):new RectangleGeometry(box,4,4);
        var group=new DrawingGroup();
        using(var dc=group.Open()) {
            dc.DrawRectangle(Brushes.Transparent,null,new Rect(0,0,24,18));
            if(fill==ShapeFill.Hatched) {
                dc.PushClip(shape);
                for(double x=-14;x<24;x+=4.5)dc.DrawLine(new Pen(brush,1.2),new Point(x,17),new Point(x+15,0));
                dc.Pop();
            }
            dc.DrawGeometry(fill is ShapeFill.Solid?brush:fill==ShapeFill.Translucent?new SolidColorBrush(Color.FromArgb(90,ink.R,ink.G,ink.B)):null,fill is ShapeFill.Solid?null:pen,shape);
            if(bubble)dc.DrawGeometry(brush,null,Geometry.Parse("M 7,14 L 7,18 L 11,14 Z"));
        }
        return group;
    }
    /// <summary>An app icon (outline over its duotone tint) as a segment drawing: 18 px tall, centred on the segments' 24×18 grid.</summary>
    private static Drawing IconDrawing(string name,ColorRgba ink)
    {
        var group=new DrawingGroup();var brush=new SolidColorBrush(Color.FromRgb(ink.R,ink.G,ink.B));brush.Freeze();
        var place=new TransformGroup{Children={new ScaleTransform(18/UI.AppIcons.Grid,18/UI.AppIcons.Grid),new TranslateTransform(3,0)}};place.Freeze();
        Geometry Placed(string data){var geometry=Geometry.Parse("F1 "+data).Clone();geometry.Transform=place;return geometry;}
        using(var dc=group.Open()) {
            dc.DrawRectangle(Brushes.Transparent,null,new Rect(0,0,24,18));
            if(UI.AppIcons.Tints.TryGetValue(name,out var tint)){dc.PushOpacity(UI.AppIcons.TintOpacity);dc.DrawGeometry(brush,null,Placed(tint));dc.Pop();}
            dc.DrawGeometry(brush,null,Placed(UI.AppIcons.Paths[name]));
        }
        return group;
    }
    /// <summary>Editable value beside a slider: wheel and ↑↓ step it, typing plus Enter or leaving the field applies it, Esc restores it.</summary>
    /// <param name="unit">"%" shows a 0–1 value as a percentage; any other unit is appended as is.</param>
    private TextBox NumericField(Slider slider,string label,double step,string unit="")
    {
        var percent=unit=="%";
        string Format(double value)=>percent?$"{value*100:0}%":$"{value:0.##}{unit}";
        var owner=surface.Selected;
        var input=new TextBox {Text=Format(slider.Value),Width=percent || unit.Length>0?48:36,Style=(Style)Application.Current.FindResource("InspectorNumber"),
            ToolTip=$"{label} · {Format(slider.Minimum)}–{Format(slider.Maximum)} · 휠·↑↓로 조절 (Shift 5칸) · 숫자 입력 후 Enter"};
        System.Windows.Automation.AutomationProperties.SetName(input,label+" 숫자 입력");
        bool TryRead(out double value) {
            var text=input.Text.Trim().TrimEnd('%','×','x','X').Trim();
            if(!double.TryParse(text,System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.CurrentCulture,out value) &&
               !double.TryParse(text,System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.InvariantCulture,out value))return false;
            if(percent)value/=100;
            if(!double.IsFinite(value))return false;
            value=Math.Clamp(value,slider.Minimum,slider.Maximum);return true;
        }
        void Step(int notches)=>slider.Value=Math.Clamp(Math.Round(slider.Value+notches*step,4),slider.Minimum,slider.Maximum);
        slider.ValueChanged+=(_,_)=>{if(!input.IsKeyboardFocusWithin)input.Text=Format(slider.Value);};
        input.GotKeyboardFocus+=(_,_)=>input.SelectAll();
        // The first click selects the whole value so typing replaces it, as in design tools.
        input.PreviewMouseLeftButtonDown+=(_,e)=>{if(input.IsKeyboardFocusWithin)return;input.Focus();e.Handled=true;};
        input.PreviewKeyDown+=(_,e)=>{
            if(e.Key==Key.Escape){input.Text=Format(slider.Value);input.ClearValue(Control.BorderBrushProperty);FocusEditing();e.Handled=true;}
            else if(e.Key==Key.Enter) {
                e.Handled=true;
                if(TryRead(out var number)){input.ClearValue(Control.BorderBrushProperty);slider.Value=number;input.Text=Format(slider.Value);FocusEditing();SyncInspector();}
                else {input.BorderBrush=Brushes.IndianRed;input.SelectAll();}
            }
            else if(e.Key is Key.Up or Key.Down) {
                e.Handled=true;Step((e.Key==Key.Up?1:-1)*((Keyboard.Modifiers&ModifierKeys.Shift)!=0?5:1));input.Text=Format(slider.Value);input.SelectAll();
            }
        };
        input.LostKeyboardFocus+=(_,_)=>{
            // Leaving the field applies a typed value, but never to an object selected after the field was built.
            if(input.Text!=Format(slider.Value) && surface.Selected==owner && TryRead(out var number))slider.Value=number;
            input.ClearValue(Control.BorderBrushProperty);input.Text=Format(slider.Value);
            if(!wheelEditing)Dispatcher.BeginInvoke(new Action(SyncInspector),DispatcherPriority.Background);
        };
        WheelAdjust(input,slider,step);
        return input;
    }
    private DispatcherTimer? wheelIdle;
    private bool wheelEditing;
    /// <summary>Wheel turns over a property join one undo step, closed by a short pause or by any other pointer or key input.</summary>
    private void BeginWheelEdit()
    {
        if(wheelIdle==null) {
            wheelIdle=new DispatcherTimer {Interval=TimeSpan.FromMilliseconds(450)};wheelIdle.Tick+=(_,_)=>EndWheelEdit();
            surface.PreviewMouseDown+=(_,_)=>EndWheelEdit();PreviewKeyDown+=(_,_)=>EndWheelEdit();
        }
        if(!wheelEditing){wheelEditing=true;document.BeginEdit();}
        wheelIdle.Stop();wheelIdle.Start();
    }
    /// <summary>Test hook: closes the current wheel turn as a pause would.</summary>
    internal void FinishWheelEdit()=>EndWheelEdit();
    private void EndWheelEdit(){wheelIdle?.Stop();if(!wheelEditing)return;wheelEditing=false;document.EndEdit();SyncInspector();}
    /// <summary>Lets the wheel over <paramref name="element"/> step the slider; Shift takes five steps. High-resolution wheels add up to whole notches.</summary>
    private void WheelAdjust(UIElement element,Slider slider,double step)
    {
        var pending=0;
        element.PreviewMouseWheel+=(_,e)=>{
            e.Handled=true;if(!slider.IsEnabled)return;
            pending+=e.Delta;var notches=pending/120;if(notches==0)return;pending-=notches*120;
            if((Keyboard.Modifiers&ModifierKeys.Shift)!=0)notches*=5;
            var next=Math.Clamp(Math.Round(slider.Minimum+Math.Round((slider.Value-slider.Minimum)/step+notches)*step,4),slider.Minimum,slider.Maximum);
            if(Math.Abs(next-slider.Value)<1e-9)return;
            BeginWheelEdit();slider.Value=next;
        };
    }
    private void ShowPresets(Button anchor,AnnotationKind kind)
    {
        var popup=new Popup {PlacementTarget=anchor,Placement=PlacementMode.Bottom,StaysOpen=false,AllowsTransparency=true};
        var panel=new StackPanel {Width=300};
        panel.Children.Add(new TextBlock {Text="스타일 프리셋",FontWeight=FontWeights.SemiBold,Margin=new Thickness(6,4,6,8)});
        foreach(var preset in EditorPresets.For(kind)) {
            var sample=preset.Sample(kind);var drawing=new DrawingGroup();
            using(var dc=drawing.Open()) {
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(247,249,252)),null,new Rect(0,0,164,70));
                ImageRenderer.PaintAnnotation(dc,source,sample);
            }
            var row=new DockPanel();var preview=new Image {Source=new DrawingImage(drawing),Width=132,Height=56,Margin=new Thickness(0,0,10,0)};DockPanel.SetDock(preview,Dock.Left);row.Children.Add(preview);
            row.Children.Add(new TextBlock {Text=preset.Name,VerticalAlignment=VerticalAlignment.Center,FontSize=12});
            var button=new Button {Content=row,HorizontalContentAlignment=HorizontalAlignment.Left,Margin=new Thickness(2),Padding=new Thickness(6),ToolTip=preset.Name+" · 선택 객체와 다음 그리기에 적용"};
            System.Windows.Automation.AutomationProperties.SetName(button,preset.Name);
            button.Click+=(_,_)=>{var size=preset.Size*PresetScale;surface.Ink=preset.Color;surface.Thickness=size;surface.InkStyle=preset.Style;surface.ApplyStyle();toolStyles[kind]=(preset.Color,size,preset.Style);popup.IsOpen=false;SyncInspector();FocusEditing();};panel.Children.Add(button);
        }
        popup.Child=PopupFrame(panel,8);
        KeyboardNavigation.SetTabNavigation(panel,KeyboardNavigationMode.Cycle);
        popup.Opened+=(_,_)=>panel.Children.OfType<Button>().FirstOrDefault()?.Focus();
        panel.PreviewKeyDown+=(_,e)=>{if(e.Key==Key.Escape){popup.IsOpen=false;anchor.Focus();e.Handled=true;}};
        popup.IsOpen=true;
    }
    private static string ToolName(AnnotationKind? kind)=>kind switch {AnnotationKind.Magnifier=>"돋보기",AnnotationKind.Spotlight=>"Spotlight",AnnotationKind.Image=>"추가 이미지",AnnotationKind.Arrow=>"화살표",AnnotationKind.Text=>"텍스트",AnnotationKind.Step=>"번호",AnnotationKind.Rectangle=>"사각형",AnnotationKind.Ellipse=>"타원",AnnotationKind.Pen=>"펜",AnnotationKind.Line=>"선",AnnotationKind.Pixelate=>"모자이크",AnnotationKind.Blur=>"흐림",AnnotationKind.Highlight=>"형광펜",_=>"가림"};
    private void ShowColors(Button anchor)
    {
        var popup=new Popup {PlacementTarget=anchor,Placement=PlacementMode.Bottom,StaysOpen=false,AllowsTransparency=true};
        var panel=new StackPanel();popup.Child=PopupFrame(panel,10);
        var palette=new WrapPanel {Width=220};panel.Children.Add(palette);
        foreach(var c in new[]{Colors.Crimson,Colors.Red,Colors.Orange,Colors.Gold,Colors.LimeGreen,Colors.Teal,Colors.DodgerBlue,Colors.MediumPurple,Colors.Black,Colors.DimGray,Colors.White,Colors.LightGray}) {
            var button=new Button {Style=(Style)Application.Current.FindResource("SwatchButton"),Background=new SolidColorBrush(c),Width=30,Height=28,Margin=new Thickness(3),BorderThickness=new Thickness(1),ToolTip=c.ToString()};palette.Children.Add(button);
            button.Click+=(_,_)=>{surface.Ink=new(c.R,c.G,c.B,c.A);surface.ApplyStyle();popup.IsOpen=false;SyncInspector();};
        }
        var savedHeader=new TextBlock {Text="내 색상",FontSize=11,Margin=new Thickness(4,8,4,2)};savedHeader.SetResourceReference(TextBlock.ForegroundProperty,"MutedBrush");panel.Children.Add(savedHeader);
        var saved=new WrapPanel {Width=220};panel.Children.Add(saved);
        foreach(var keep in ColorPalette.Colors) {
            var color=keep;var button=new Button {Style=(Style)Application.Current.FindResource("SwatchButton"),Background=new SolidColorBrush(Color.FromArgb(color.A,color.R,color.G,color.B)),Width=30,Height=28,Margin=new Thickness(3),BorderThickness=new Thickness(1),ToolTip=PixelProbe.Hex(color)+" · 오른쪽 클릭으로 삭제"};saved.Children.Add(button);
            System.Windows.Automation.AutomationProperties.SetName(button,"저장한 색 "+PixelProbe.Hex(color));
            button.Click+=(_,_)=>{surface.Ink=color;surface.ApplyStyle();popup.IsOpen=false;SyncInspector();};
            button.MouseRightButtonUp+=(_,_)=>{ColorPalette.Remove(color);popup.IsOpen=false;ShowColors(anchor);};
        }
        var addColor=new Button {Content="＋",Width=30,Height=28,Margin=new Thickness(3),Padding=new Thickness(0),ToolTip="현재 색 저장"};System.Windows.Automation.AutomationProperties.SetName(addColor,"현재 색 저장");
        addColor.Click+=(_,_)=>{ColorPalette.Add(surface.Ink with {A=255});popup.IsOpen=false;ShowColors(anchor);};saved.Children.Add(addColor);
        var hex=new TextBox {Text=$"#{surface.Ink.R:X2}{surface.Ink.G:X2}{surface.Ink.B:X2}",Margin=new Thickness(3,8,3,3),ToolTip="#RRGGBB 또는 #AARRGGBB · Enter 적용"};panel.Children.Add(hex);
        hex.KeyDown+=(_,e)=>{if(e.Key!=Key.Enter)return;try {var c=(Color)ColorConverter.ConvertFromString(hex.Text);surface.Ink=new(c.R,c.G,c.B,c.A);surface.ApplyStyle();popup.IsOpen=false;SyncInspector();}catch(FormatException){hex.ToolTip="색상 형식을 확인하세요: #FF6633";}e.Handled=true;};
        popup.IsOpen=true;
    }
    internal void BeginTextEdit(Annotation a,bool create)
    {
        if(!FinishTextEdit(true))return;if(textEditor!=null)return;surface.CancelGesture();selectionBeforeTextEdit=surface.Selected;styleBeforeTextEdit=(surface.Ink,surface.Thickness,surface.InkStyle);editingText=a;newText=create;composingText=false;surface.Selected=create?null:a.Id;
        surface.SetTextEditing(create?null:a.Id);
        textEditor=new TextBox {Style=(Style)Application.Current.FindResource("EditorInlineTextBox"),Text=create?TextPlaceholder:a.Text,MaxLength=8192,AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,
            Foreground=Brushes.Transparent,Background=Brushes.Transparent,BorderBrush=Brushes.DodgerBlue,BorderThickness=new Thickness(2)};
        textLayer.Children.Add(textEditor);UpdateTextEditorLayout();
        textEditor.TextChanged+=(_,_)=>UpdateTextEditorLayout();
        TextCompositionManager.AddPreviewTextInputStartHandler(textEditor,(_,_)=>composingText=true);
        TextCompositionManager.AddPreviewTextInputHandler(textEditor,(_,_)=>composingText=false);
        textEditor.PreviewKeyDown+=(_,e)=>{if(composingText)return;if(e.Key==Key.Escape){FinishTextEdit(false);e.Handled=true;}else if(e.Key==Key.Enter && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)){FinishTextEdit(true);e.Handled=true;}
            else if(Keyboard.Modifiers==ModifierKeys.Control && Ui.Pressed(e) is Key.B or Key.I or Key.U){var format=Ui.Pressed(e);ChangeTextStyle(s=>format==Key.B?s with {Bold=!s.Bold}:format==Key.I?s with {Italic=!s.Italic}:s with {Underline=!s.Underline});SyncInspector();e.Handled=true;}};
        // New text starts as selected placeholder: typing replaces it, leaving it alone inserts something visible.
        textEditor.Focus();if(create)textEditor.SelectAll();else textEditor.CaretIndex=textEditor.Text.Length;SyncInspector();
        // The mouse press that opened this box is still bubbling, and the ScrollViewer around the canvas takes focus when it arrives. Focus again after it.
        var opened=textEditor;
        Dispatcher.BeginInvoke(()=>{if(textEditor!=opened)return;opened.Focus();if(create && opened.Text==TextPlaceholder)opened.SelectAll();},DispatcherPriority.Input);
        status.Text="이미지 위에 입력하세요 · Enter 줄바꿈 · Ctrl+Enter 완료 · Esc 취소";
    }
    private void FocusEditing(){if(textEditor!=null)textEditor.Focus();else surface.Focus();}
    internal bool InspectorShown=>inspector.Visibility==Visibility.Visible;
    private const string TextPlaceholder="텍스트";
    /// <summary>Changes the text style for new text, the selected text, and text being typed right now.</summary>
    private void ChangeTextStyle(Func<AnnotationStyle,AnnotationStyle> change)
    {
        surface.InkStyle=change(surface.InkStyle);
        if(editingText is Annotation typing && textEditor!=null){editingText=typing with {Style=change(typing.Appearance)};UpdateTextEditorLayout();textEditor.Focus();}
    }
    private void UpdateTextEditorLayout()
    {
        if(textEditor is null || editingText is not Annotation a)return;
        var z=surface.Zoom;var preview=EditedText(a,textEditor.Text);surface.SetTextPreview(preview);
        var b=ImageRenderer.TextBounds(preview);
        EditorChrome.SetCornerRadius(textEditor,new CornerRadius(a.Appearance.Bubble?Math.Min(a.Appearance.CornerRadius,Math.Min(b.Width,b.Height)/2)*z+2:2));
        textEditor.FontSize=Math.Max(14,a.Thickness*5)*z;textEditor.FontWeight=a.Appearance.Bold?FontWeights.SemiBold:FontWeights.Normal;
        textEditor.FontFamily=TextFonts.For(a.Appearance.FontFamily);textEditor.FontStyle=a.Appearance.Italic?FontStyles.Italic:FontStyles.Normal;
        textEditor.TextDecorations=a.Appearance.Underline?TextDecorations.Underline:null;
        textEditor.TextAlignment=a.Appearance.Align switch {TextAlign.Center=>TextAlignment.Center,TextAlign.Right=>TextAlignment.Right,_=>TextAlignment.Left};
        // The box only carries the caret and selection: its own glyphs are transparent and the export renderer paints the text below it,
        // so nothing moves when typing ends. WPF insets a TextBox's text by 2 px on each side; the box is widened by that much so the
        // caret lines up with the painted glyphs and lines wrap at the same width.
        textEditor.Foreground=Brushes.Transparent;textEditor.Background=Brushes.Transparent;
        textEditor.CaretBrush=a.Appearance.Bubble?ImageRenderer.Contrast(a.Color):ImageRenderer.BrushOf(a.Color with {A=255});
        textEditor.Padding=a.Appearance.Bubble?new Thickness(10*z,8*z,10*z,8*z):new Thickness(0);
        textEditor.Width=b.Width*z+4+2*TextBoxInset;textEditor.Height=Math.Min(32768,b.Height)*z+4;
        textEditor.VerticalScrollBarVisibility=b.Height>32768?ScrollBarVisibility.Auto:ScrollBarVisibility.Hidden;
        Canvas.SetLeft(textEditor,(b.X-document.Crop.X)*z-2-TextBoxInset);Canvas.SetTop(textEditor,(b.Y-document.Crop.Y)*z-2);
        typingPreview.Show(source,preview,z,document.Crop);
        // The editable layer may grow while typing; the image and document are unchanged until commit.
        textLayer.Width=Math.Max(surface.Width,(b.Right-document.Crop.X)*z+4+TextBoxInset);
        textLayer.Height=Math.Max(surface.Height,(b.Y-document.Crop.Y)*z+textEditor.Height+4);
        stage.Width=Math.Max(surface.Width,textLayer.Width);stage.Height=Math.Max(surface.Height,textLayer.Height);
    }
    /// <summary>Space WPF keeps between a TextBox's edge and its text, in screen pixels.</summary>
    private const double TextBoxInset=2;
    /// <summary>The text as typed so far. Typing preview and commit both use this, so a new callout's tail is placed once, the same way.</summary>
    private Annotation EditedText(Annotation original,string value)
    {
        var updated=original with {Text=value};
        if(newText && updated.Appearance.Bubble && updated.Appearance.ShowTail) {
            var b=ImageRenderer.TextBounds(updated);var crop=document.Crop;
            var y=b.Bottom+28<=crop.Bottom?b.Bottom+28:b.Top-28>=crop.Y?b.Top-28:b.Bottom+28;
            updated=updated with {Tail=new(b.Left+b.Width*.35,y)};
        }
        return updated;
    }
    internal bool FinishTextEdit(bool commit)
    {
        FinishNudge();
        if(textEditor==null || editingText is not Annotation a)return true;
        if(commit && composingText){status.Text="한글 조합을 끝낸 뒤 다시 완료하세요.";textEditor.Focus();return false;}
        var value=textEditor.Text;
        try {
            if(commit) {
                if(!string.IsNullOrWhiteSpace(value)) {
                    // Keep the width used during typing, including an existing manually resized body.
                    surface.CommitText(EditedText(a,value),newText);surface.Selected=a.Id;
                } else if(!newText)document.Delete(a.Id);
            }
        } catch(Exception error) when(error is ArgumentException or InvalidOperationException or OverflowException) {status.Text=error.Message;UpdateTextEditorLayout();textEditor.Focus();return false;}
        textLayer.Children.Remove(textEditor);typingPreview.Clear();textLayer.ClearValue(WidthProperty);textLayer.ClearValue(HeightProperty);textEditor=null;editingText=null;composingText=false;surface.SetTextEditing(null);
        if(!commit){surface.Selected=selectionBeforeTextEdit;surface.Ink=styleBeforeTextEdit.Ink;surface.Thickness=styleBeforeTextEdit.Thickness;surface.InkStyle=styleBeforeTextEdit.Style;}
        // Placing one text hands the toolbar back to the select tool, so the next click selects instead of starting more text.
        if(surface.Tool==AnnotationKind.Text){toolStyles[AnnotationKind.Text]=(surface.Ink,surface.Thickness,surface.InkStyle);surface.Tool=null;}
        SyncStage();if(fitMode)Fit();surface.Focus();SyncInspector();return true;
    }
    private void Fit()
    {
        if(textEditor!=null || scroll.ViewportWidth<=1 || scroll.ViewportHeight<=1)return;
        var pad=2*document.Backdrop.PaddingPixels;
        surface.SetZoom(Math.Min(1,Math.Min(Math.Max(1,scroll.ViewportWidth-60)/(document.Crop.Width+pad),Math.Max(1,scroll.ViewportHeight-60)/(document.Crop.Height+pad))));SyncStage();UpdateStatus();
    }
    private bool FitCrop(){if(!surface.FitCropToContent())status.Text="가장자리에 단색 여백이 없습니다.";return true;}
    private void UpdateCropStatus(){if(surface.PendingCrop is RectD c)status.Text=$"{(surface.CropTool?"자르기":"범위")} {c.Width:0}×{c.Height:0} · 방향키 이동 · Alt+방향키 크기 · [ ] 확장/축소 · A 내용에 맞춤 · Enter 자르기"+(surface.CropTool?"":" · Delete 범위 취소");}
    /// <summary>Delete on a range box only dismisses the box; it never changes the image.</summary>
    private bool DismissRegion()
    {
        if(!surface.RegionActive)return false;
        surface.ClearCrop();status.Text="범위를 취소했습니다.";return true;
    }
    /// <summary>Ctrl+2: zoom so the pending crop or the selected object fills the view.</summary>
    private void ZoomToSelection()
    {
        RectD? target=surface.PendingCrop ?? surface.Selection?.Bounds;
        if(target is not RectD r || r.Width<1 || r.Height<1 || scroll.ViewportWidth<=1){status.Text="확대할 선택 영역이 없습니다. 자르기 범위나 객체를 먼저 선택하세요.";return;}
        fitMode=false;
        surface.SetZoom(Math.Min((scroll.ViewportWidth-60)/r.Width,(scroll.ViewportHeight-60)/r.Height));
        CenterOn(r.X+r.Width/2,r.Y+r.Height/2);
    }
    /// <summary>Q/W: look closely at one corner of the pending crop or selected object, for precise adjustment.</summary>
    internal void ZoomToCorner(bool bottomRight)
    {
        RectD? target=surface.PendingCrop ?? surface.Selection?.Bounds;
        if(target is not RectD r || scroll.ViewportWidth<=1){status.Text="확대할 선택 영역이 없습니다. 자르기 범위나 객체를 먼저 선택하세요.";return;}
        fitMode=false;surface.SetZoom(Math.Max(surface.Zoom,16/VisualTreeHelper.GetDpi(surface).DpiScaleX));
        CenterOn(bottomRight?r.Right:r.X,bottomRight?r.Bottom:r.Y);
    }
    /// <summary>Z: jump to 200% under the pointer, and back to the fitted view.</summary>
    internal void QuickZoom()
    {
        if(!fitMode){fitMode=true;Fit();return;}
        var pointer=Mouse.GetPosition(scroll);
        var inside=pointer.X>=0 && pointer.Y>=0 && pointer.X<=scroll.ActualWidth && pointer.Y<=scroll.ActualHeight;
        ZoomAt(2/VisualTreeHelper.GetDpi(surface).DpiScaleX,inside?pointer:new Point(scroll.ActualWidth/2,scroll.ActualHeight/2));
    }
    private void CenterOn(double x,double y)
    {
        SyncStage();scroll.UpdateLayout();
        var center=surface.TranslatePoint(new Point((x-document.Crop.X)*surface.Zoom,(y-document.Crop.Y)*surface.Zoom),scroll);
        scroll.ScrollToHorizontalOffset(scroll.HorizontalOffset+center.X-scroll.ViewportWidth/2);
        scroll.ScrollToVerticalOffset(scroll.VerticalOffset+center.Y-scroll.ViewportHeight/2);
        scroll.UpdateLayout();UpdateStatus();
    }
    private void Print()
    {
        if(!FinishTextEdit(true))return;document.EndEdit();
        try{ImageActions.Print(BackdropRenderer.Export(source,document),this);}
        catch(Exception ex){ShowError("인쇄 실패",ex);}
    }
    private void SetActualSize()=>ZoomAt(1/VisualTreeHelper.GetDpi(surface).DpiScaleX,new(scroll.ActualWidth/2,scroll.ActualHeight/2));
    private void ChangeZoom(double factor,Point? anchor=null)=>ZoomAt(surface.Zoom*factor,anchor ?? new Point(scroll.ActualWidth/2,scroll.ActualHeight/2));
    internal void ZoomAt(double zoom,Point anchor)
    {
        if(!FinishTextEdit(true))return;surface.CancelGesture();scroll.UpdateLayout();
        var before=scroll.TranslatePoint(anchor,surface);var oldZoom=surface.Zoom;
        fitMode=false;surface.SetZoom(zoom);SyncStage();scroll.UpdateLayout();
        var after=surface.TranslatePoint(new Point(before.X/oldZoom*surface.Zoom,before.Y/oldZoom*surface.Zoom),scroll);
        scroll.ScrollToHorizontalOffset(scroll.HorizontalOffset+after.X-anchor.X);
        scroll.ScrollToVerticalOffset(scroll.VerticalOffset+after.Y-anchor.Y);
        scroll.UpdateLayout();UpdateStatus();
    }
    internal void NudgeKeyDown(Key key,bool shift)
    {
        if(surface.Selection is null)return;
        if(nudgeKeys.Count==0){surface.CancelGesture();document.BeginEdit();}
        nudgeKeys.Add(key);var step=shift?10:1;
        surface.Nudge(key==Key.Left?-step:key==Key.Right?step:0,key==Key.Up?-step:key==Key.Down?step:0);
    }
    internal void NudgeKeyUp(Key key){if(nudgeKeys.Count==1 && nudgeKeys.Contains(key))FinishNudge();else nudgeKeys.Remove(key);}
    private void FinishNudge(){if(nudgeKeys.Count==0)return;nudgeKeys.Clear();document.EndEdit();}
    internal bool LayersShown=>layers.Visibility==Visibility.Visible;
    internal LayerPanel Layers=>layers;
    internal void ShowLayers(bool show)
    {
        layersOpen=show;layers.Visibility=show?Visibility.Visible:Visibility.Collapsed;layerTab.Visibility=show?Visibility.Collapsed:Visibility.Visible;
    }
    private void UpdateStatus(){var pad=2*document.Backdrop.PaddingPixels;var k=document.ExportScale;
        dimensions.Text=$"{Math.Round((document.Crop.Width+pad)*k):0}×{Math.Round((document.Crop.Height+pad)*k):0}"+(pad>0?" · 배경":"")+(k!=1?$" · {k:P0}":"");}
    private void OnKey(object sender,KeyEventArgs e)
    {
        if(e.OriginalSource is TextBox || textEditor!=null || IsPropertyInput(e.OriginalSource as DependencyObject))return;
        var pressed=Ui.Pressed(e);
        if(pressed is not (Key.Left or Key.Right or Key.Up or Key.Down))FinishNudge();
        var ctrl=Keyboard.Modifiers.HasFlag(ModifierKeys.Control);var shift=Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        if(surface.RegionActive && !ctrl) {
            // Range precision like the capture overlay, for the crop tool and the select-mode range box: arrows move, Alt+arrows resize, [ ] grow/shrink, A fits to content.
            var key=pressed==Key.System?e.SystemKey:pressed;var step=shift?10:1;var alt=Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
            int dx=key==Key.Left?-step:key==Key.Right?step:0,dy=key==Key.Up?-step:key==Key.Down?step:0;
            bool handled=key switch {
                Key.Left or Key.Right or Key.Up or Key.Down=>surface.NudgeCrop(dx,dy,alt),
                Key.OemOpenBrackets=>surface.GrowCrop(-step),Key.OemCloseBrackets=>surface.GrowCrop(step),
                Key.A=>FitCrop(),_=>false};
            if(handled){UpdateCropStatus();e.Handled=true;return;}
        }
        if(ctrl) {
            switch(pressed) {
                case Key.Z:surface.CancelGesture();if(shift)document.Redo();else document.Undo();break;
                case Key.Y:surface.CancelGesture();document.Redo();break;
                case Key.V:PasteImage();break;case Key.O:InsertImageFile();break;
                case Key.A:if(shift)_=CaptureIntoDocumentAsync();else return;break;
                case Key.Enter:if(surface.Selection is {Kind:AnnotationKind.Highlight})surface.ChangeSelected(a=>a with {Style=a.Appearance with {MarkerCap=(MarkerCap)(((int)a.Appearance.MarkerCap+1)%3)}});else return;break;
                case Key.C:_=CopyAsync();break;case Key.S:Save(shift);break;case Key.P:Print();break;
                case Key.D:surface.DuplicateSelected();break;
                case Key.L:ShowLayers(layers.Visibility!=Visibility.Visible);break;
                case Key.OemCloseBrackets:layers.Restack(shift?LayerMove.Front:LayerMove.Forward);break;
                case Key.OemOpenBrackets:layers.Restack(shift?LayerMove.Back:LayerMove.Backward);break;
                case Key.D0:fitMode=true;Fit();break;case Key.D1:SetActualSize();break;case Key.D2:ZoomToSelection();break;
                case Key.OemPlus:case Key.Add:ChangeZoom(1.25);break;case Key.OemMinus:case Key.Subtract:ChangeZoom(.8);break;
                default:return;
            }
            e.Handled=true;return;
        }
        switch(pressed) {
            case Key.Tab when e.OriginalSource==surface && hoverColor is ColorRgba hovered:
                var hex=PixelProbe.Hex(hovered);
                try{Clipboard.SetText(hex);status.Text=hex+" 복사됨";}catch(System.Runtime.InteropServices.ExternalException){status.Text=hex+" · 다른 앱이 클립보드를 사용 중입니다";}
                break;
            case Key.Delete:if(!DismissRegion())surface.DeleteSelected();break;
            case Key.Escape:if(surface.Tool is null && !surface.CropTool && !surface.PickColorTool && !surface.MeasureTool && surface.Selected is null && surface.PendingCrop is null)_=DismissWithEscapeAsync();else SetTool(null);break;
            case Key.Enter:surface.ApplyCrop();break;
            case Key.V:SetTool(null);break;case Key.A:SetTool(AnnotationKind.Arrow);break;case Key.L:SetTool(AnnotationKind.Line);break;
            case Key.R:SetTool(AnnotationKind.Rectangle);break;case Key.O:SetTool(AnnotationKind.Ellipse);break;case Key.P:SetTool(AnnotationKind.Pen);break;
            case Key.T:SetTool(AnnotationKind.Text);break;case Key.N:SetTool(AnnotationKind.Step);break;case Key.H:SetTool(AnnotationKind.Highlight);break;
            case Key.G:SetTool(AnnotationKind.Magnifier);break;case Key.S:SetTool(AnnotationKind.Spotlight);break;
            case Key.M:SetTool(AnnotationKind.Pixelate);break;case Key.B:SetTool(AnnotationKind.Blur);break;case Key.C:StartCrop();break;case Key.I:StartColorPick();break;case Key.U:StartMeasure();break;
            case Key.Z:QuickZoom();break;case Key.Q:ZoomToCorner(false);break;case Key.W:ZoomToCorner(true);break;
            case Key.Left:case Key.Right:case Key.Up:case Key.Down:NudgeKeyDown(pressed,shift);break;
            default:return;
        }
        e.Handled=true;
    }
    private static bool IsPropertyInput(DependencyObject? target)
    {
        while(target!=null) {
            if(target is ComboBox or ComboBoxItem or Slider)return true;
            target=target is Visual?VisualTreeHelper.GetParent(target):LogicalTreeHelper.GetParent(target);
        }
        return false;
    }
    private async Task ProcessTextOnlyAsync(Annotation selected)
    {
        try {
            if(!FinishTextEdit(true))return;document.EndEdit();
            var capturedRevision=revision;
            var region=selected.Bounds.Intersect(document.Canvas);
            if(region.IsEmpty)return;
            var snapshot=new EditableDocument(source.PixelWidth,source.PixelHeight);snapshot.ExpandToInclude(document.Canvas);
            foreach(var a in document.Annotations.Where(a=>a.Id!=selected.Id && a.Kind!=AnnotationKind.Spotlight))snapshot.Add(a);
            snapshot.CropTo(region);var image=ImageRenderer.Render(source,snapshot);
            status.Text="처리할 글자 영역을 찾는 중…";
            var boxes=await TesseractOcr.FindTextRegionsAsync(image);
            if(revision!=capturedRevision || surface.Selected!=selected.Id || document.Annotations.FirstOrDefault(a=>a.Id==selected.Id)!=selected){status.Text="선택 영역이 바뀌어 텍스트 처리를 취소했습니다.";return;}
            ApplyTextRegions(selected,region,boxes);
        } catch(Exception error){ShowError("텍스트 영역 처리",error);}
    }
    internal void ApplyTextRegions(Annotation selected,RectD region,IReadOnlyList<Rect> boxes)
    {
        if(document.Annotations.FirstOrDefault(a=>a.Id==selected.Id)!=selected)return;
        var rectangles=boxes.Select(box=>new RectD(Math.Floor(region.X)+box.X-2,Math.Floor(region.Y)+box.Y-2,box.Width+4,box.Height+4).Intersect(region)).Where(r=>!r.IsEmpty).ToArray();
        if(rectangles.Length>200)throw new InvalidOperationException("문자 영역이 너무 많습니다. 더 작은 영역에서 처리해 주세요.");
        if(rectangles.Length==0){status.Text="인식된 글자가 없어 기존 효과를 유지했습니다.";return;}
        document.BeginEdit();
        try {
            document.Delete(selected.Id);Guid? first=null;
            foreach(var r in rectangles) {var id=Guid.NewGuid();first??=id;document.Add(selected with {Id=id,Start=new(r.X,r.Y),End=new(r.Right,r.Bottom)});}
            document.EndEdit();surface.Selected=first;surface.Focus();SyncInspector();status.Text=$"{rectangles.Length}개 글자 영역만 처리했습니다 · Ctrl+Z 취소";
        } catch {document.CancelEdit();throw;}
    }
    /// <summary>The editor's own export is being dragged out; dropping it back onto itself is ignored.</summary>
    private bool draggingOut;
    /// <summary>Image files or pictures dropped on the canvas area become image objects where they land.</summary>
    private void AcceptDroppedImages()
    {
        scroll.AllowDrop=true;scroll.Background=Brushes.Transparent;
        string[] Files(IDataObject data)=>data.GetData(DataFormats.FileDrop) is string[] files?files.Where(ImageActions.IsImage).ToArray():[];
        bool Accepts(IDataObject data)=>!draggingOut && (Files(data).Length>0 || data.GetDataPresent(DataFormats.Bitmap));
        void Over(object sender,DragEventArgs e){e.Effects=Accepts(e.Data)?DragDropEffects.Copy:DragDropEffects.None;e.Handled=true;}
        scroll.DragEnter+=Over;scroll.DragOver+=Over;
        scroll.Drop+=(_,e)=>{
            if(!Accepts(e.Data))return;e.Handled=true;
            var at=surface.PointerPosition(e.GetPosition(surface));
            try {
                var files=Files(e.Data);
                var images=files.Length>0?files.Select(ImageActions.Load).ToArray():e.Data.GetData(DataFormats.Bitmap) is BitmapSource picture?[picture]:[];
                for(int i=0;i<images.Length;i++)DropImage(images[i],new(at.X+i*24,at.Y+i*24));
            } catch(Exception error) when(error is IOException or NotSupportedException or FileFormatException or ArgumentException or InvalidOperationException or UnauthorizedAccessException){ShowError("이미지 추가",error);}
        };
    }
    /// <summary>Test hook and drop target: adds an image centred on a point of the image.</summary>
    internal void DropImage(BitmapSource image,PointD at)
    {
        if(!FinishTextEdit(true))return;surface.CancelGesture();if(!image.IsFrozen && image.CanFreeze)image.Freeze();
        surface.InsertImage(image,at);status.Text="이미지를 놓은 자리에 추가했습니다 · 가장자리·가운데에 맞춤 · Ctrl+Z 취소";
    }
    public void AddCapturedImage(BitmapSource image)
    {
        if(!FinishTextEdit(true))return;surface.CancelGesture();surface.InsertImage(image);status.Text="이미지를 추가했습니다 · 큰 이미지는 캡처 크기에 맞춰 줄입니다 · 핸들로 크기 조절 · Ctrl+Z 취소";
    }
    private void PasteImage()
    {
        try {if(Clipboard.GetImage() is BitmapSource image)AddCapturedImage(image);else if(Clipboard.ContainsFileDropList() && Clipboard.GetFileDropList().Cast<string>().FirstOrDefault(ImageActions.IsImage) is string path)AddCapturedImage(ImageActions.Load(path));else status.Text="클립보드에 이미지가 없습니다.";}
        catch(Exception error){ShowError("이미지 붙여넣기",error);}
    }
    private void InsertImageFile()
    {
        var dialog=new OpenFileDialog {Filter="이미지|"+ImageActions.ImagePattern};
        if(dialog.ShowDialog(this)!=true)return;
        try {AddCapturedImage(ImageActions.Load(dialog.FileName));}catch(Exception error){ShowError("이미지 추가",error);}
    }
    private async Task CaptureIntoDocumentAsync()
    {
        if(!FinishTextEdit(true))return;surface.CancelGesture();
        if(AddCaptureRequested is null){status.Text="캡처 추가는 실행 중인 Snaplet에서 사용할 수 있습니다.";return;}
        try {await AddCaptureRequested.Invoke();}catch(Exception error){ShowError("캡처 추가",error);}
    }
    private async Task CopyAsync()
    {
        var keepOpen=Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
        if(!FinishTextEdit(true))return;document.EndEdit();exporting++;
        try {
            var copied=revision;var bitmap=BackdropRenderer.Export(source,document);
            if(!await ImageActions.CopyAsync(bitmap)){status.Text="더 최근 복사 요청이 있어 취소했습니다.";return;}
            status.Text="편집 이미지를 복사했습니다.";if(revision==copied && hideAfterExport && !keepOpen)Hide();
        }catch(Exception ex){ShowError("이미지 복사 실패",ex);}
        finally {exporting--;}
    }
    private void Save(bool saveAs)
    {
        var keepOpen=Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
        if(!FinishTextEdit(true))return;document.EndEdit();var path=savedPath;
        if(saveAs || path==null) {
            var dialog=new SaveFileDialog {Filter="PNG 이미지 (*.png)|*.png|JPEG 이미지 (*.jpg)|*.jpg",FileName=path ?? ImageActions.DefaultName(),AddExtension=true,OverwritePrompt=true};
            if(dialog.ShowDialog(this)!=true)return;path=dialog.FileName;
        }
        try {ImageActions.Save(BackdropRenderer.Export(source,document),path);savedPath=path;status.Text=$"저장 완료: {path}";if(hideAfterExport && !keepOpen)Hide();}
        catch(Exception ex){ShowError("이미지 저장 실패",ex);}
    }
    /// <summary>Keeps the original and every object editable in a ".snaplet" file, unlike an exported image.</summary>
    private void SaveProject()
    {
        if(!FinishTextEdit(true))return;document.EndEdit();
        var name=projectPath ?? Path.ChangeExtension(ImageActions.DefaultName(),ProjectFile.Extension);
        var dialog=new SaveFileDialog {Filter=ProjectFileIO.DialogFilter,FileName=name,DefaultExt=ProjectFile.Extension,AddExtension=true,OverwritePrompt=true};
        if(dialog.ShowDialog(this)!=true)return;
        try{ProjectFileIO.Save(source,document,dialog.FileName);ProjectPath=dialog.FileName;status.Text=$"프로젝트를 저장했습니다 · {Path.GetFileName(dialog.FileName)}";}
        catch(Exception ex){ShowError("프로젝트 저장 실패",ex);}
    }
    /// <summary>Esc on an idle editor closes it like the original, optionally copying or saving first. The document stays reopenable.</summary>
    private async Task DismissWithEscapeAsync()
    {
        if(!FinishTextEdit(true))return;document.EndEdit();
        try {
            if(EscapeAction==EscapeAction.Copy) {
                exporting++;try{await ImageActions.CopyAsync(BackdropRenderer.Export(source,document));}finally{exporting--;}
            } else if(EscapeAction==EscapeAction.Save && EscapeSaveFolder is string folder) {
                Directory.CreateDirectory(folder);var path=Path.Combine(folder,ImageActions.DefaultName());
                ImageActions.Save(BackdropRenderer.Export(source,document),path);savedPath=path;
            }
        } catch(Exception ex){ShowError("Esc로 닫기 전 내보내기 실패",ex);return;}
        Close();
    }
    /// <summary>A screen point (physical pixels) on the monitor the editor should open on, usually where the capture was taken. Null keeps the window where it is.</summary>
    internal Native.POINT? OpenAt {get;set;}
    /// <summary>Moves the window to the monitor holding <paramref name="at"/> (centred) when it sits on another one, then fits it inside that monitor's work area.</summary>
    private void PlaceOnMonitor(Native.POINT? at)
    {
        var hwnd=new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if(hwnd==0 || WindowState!=WindowState.Normal || !Native.GetWindowRect(hwnd,out var r))return;
        var here=Native.MonitorFromPoint(new Native.POINT {X=r.Left+r.Width/2,Y=r.Top+r.Height/2},2);
        var target=at is Native.POINT p?Native.MonitorFromPoint(p,2):here;
        var info=new Native.MONITORINFOEX {Size=System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFOEX>()};
        if(!Native.GetMonitorInfo(target,ref info))return;
        var work=new PixelRect(info.Work.Left,info.Work.Top,info.Work.Width,info.Work.Height);
        var now=new PixelRect(r.Left,r.Top,r.Width,r.Height);
        if(target!=here)now=now with {X=work.X+(work.Width-now.Width)/2,Y=work.Y+(work.Height-now.Height)/2};
        var fit=WindowPlacement.FitInside(now,work);
        // SWP_NOZORDER|SWP_NOACTIVATE; moving onto a monitor with another scale lets WPF rescale through WM_DPICHANGED.
        if(fit!=new PixelRect(r.Left,r.Top,r.Width,r.Height))Native.SetWindowPos(hwnd,0,fit.X,fit.Y,fit.Width,fit.Height,0x4|0x10);
    }
    public void ShowDocument()
    {
        // A hidden editor reopened from another monitor follows the pointer there, like a new one.
        if(!IsVisible && OpenAt is not null && new System.Windows.Interop.WindowInteropHelper(this).Handle!=0)PlaceOnMonitor(OpenAt);
        Show();Activate();if(textEditor!=null)textEditor.Focus();else surface.Focus();
    }
    public void CloseForExit(){closingForExit=true;Close();}
    private void ShowError(string title,Exception ex)=>NoticeWindow.Alert(this,title,ex.Message);
}
/// <summary>Text being typed, painted by the same renderer as the export and not clipped to the image, so text that grows past the edge stays visible.</summary>
internal sealed class TypingPreview : FrameworkElement
{
    private BitmapSource? source;
    private Annotation? text;
    private double zoom=1;
    private RectD crop;
    internal Annotation? Text=>text;
    internal void Show(BitmapSource image,Annotation value,double scale,RectD canvas){source=image;text=value;zoom=scale;crop=canvas;InvalidateVisual();}
    internal void Clear(){if(text is null)return;text=null;InvalidateVisual();}
    protected override void OnRender(DrawingContext dc)
    {
        if(text is not Annotation a || source is null)return;
        dc.PushTransform(new ScaleTransform(zoom,zoom));dc.PushTransform(new TranslateTransform(-crop.X,-crop.Y));
        ImageRenderer.PaintAnnotation(dc,source,a);
        dc.Pop();dc.Pop();
    }
}
