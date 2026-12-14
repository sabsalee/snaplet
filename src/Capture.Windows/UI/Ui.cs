using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using Path=System.Windows.Shapes.Path;

namespace Capture.Windows.UI;

public static class WindowAppearance
{
    public static readonly DependencyProperty DarkChromeProperty=DependencyProperty.RegisterAttached("DarkChrome",typeof(bool),typeof(WindowAppearance),new PropertyMetadata(false,Changed));
    public static void SetDarkChrome(DependencyObject target,bool value)=>target.SetValue(DarkChromeProperty,value);
    public static bool GetDarkChrome(DependencyObject target)=>(bool)target.GetValue(DarkChromeProperty);
    private static void Changed(DependencyObject target,DependencyPropertyChangedEventArgs e)
    {
        if(target is Window w)Apply(w,e.NewValue is true);
    }
    /// <summary>Title bar colours for the editor, which follows the Windows app theme instead of always being dark.</summary>
    public static void Apply(Window w,bool dark)
    {
        void Set(){var hwnd=new WindowInteropHelper(w).Handle;if(hwnd==0)return;int enabled=dark?1:0;DwmSetWindowAttribute(hwnd,20,ref enabled,4);int caption=dark?0x00211C19:0x00F7F6F6;DwmSetWindowAttribute(hwnd,35,ref caption,4);int text=dark?0x00F6F2F0:0x001F1D1D;DwmSetWindowAttribute(hwnd,36,ref text,4);}
        if(new WindowInteropHelper(w).Handle!=0)Set();else w.SourceInitialized+=(_,_)=>Set();
    }
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hwnd,int attribute,ref int value,int size);
}

public static class EditorChrome
{
    public static readonly DependencyProperty CornerRadiusProperty=DependencyProperty.RegisterAttached("CornerRadius",typeof(CornerRadius),typeof(EditorChrome),new PropertyMetadata(new CornerRadius(8)));
    public static void SetCornerRadius(DependencyObject target,CornerRadius value)=>target.SetValue(CornerRadiusProperty,value);
    public static CornerRadius GetCornerRadius(DependencyObject target)=>(CornerRadius)target.GetValue(CornerRadiusProperty);
}

internal static class Ui
{
    /// <summary>A palette colour for the Windows app theme, matching windows themed with <see cref="Editor.EditorTheme.FollowSystem"/>.</summary>
    internal static Brush Brush(string key)=>!Editor.EditorTheme.SystemUsesDark() && Editor.EditorTheme.Light.Contains(key)?(Brush)Editor.EditorTheme.Light[key]:Dark.Brush(key);
    internal static Brush Page=>Brush("PageBrush");internal static Brush Card=>Brush("CardBrush");internal static Brush Raised=>Brush("RaisedBrush");
    internal static Brush Text=>Brush("TextBrush");internal static Brush Muted=>Brush("MutedBrush");internal static Brush Accent=>Brush("AccentBrush");internal static Brush Line=>Brush("BorderBrush");
    /// <summary>The dark palette whatever the Windows theme, for surfaces that float over images such as the capture popup.</summary>
    internal static class Dark
    {
        internal static Brush Brush(string key)=>(Brush)Application.Current.FindResource(key);
        internal static Brush Card=>Brush("CardBrush");internal static Brush Text=>Brush("TextBrush");internal static Brush Muted=>Brush("MutedBrush");
        internal static Brush Accent=>Brush("AccentBrush");internal static Brush Line=>Brush("BorderBrush");
    }
    /// <summary>The interface typeface: Pretendard (bundled, SIL OFL) for Korean and Latin alike, falling back to the system UI fonts.</summary>
    internal static readonly FontFamily Font=new(new Uri("pack://application:,,,/"),"./Fonts/#Pretendard, Segoe UI Variable Text, Segoe UI, Malgun Gothic");
    /// <summary>
    /// Gives a window the interface font and Ideal text layout as local values, so everything inside inherits them.
    /// The theme's implicit Window style never reaches Window subclasses, and a default value is not inherited by children.
    /// </summary>
    internal static void Dress(Window window){window.FontFamily=Font;TextOptions.SetTextFormattingMode(window,TextFormattingMode.Ideal);}
    internal static TextBlock Label(string text,double size=13,Brush? ink=null,FontWeight? weight=null)=>new(){Text=text,FontSize=size,Foreground=ink??Text,FontWeight=weight??FontWeights.Normal,TextWrapping=TextWrapping.Wrap};
    /// <summary>The physical key. With the Korean IME in Hangul mode WPF reports letter keys as ImeProcessed, which would break letter shortcuts.</summary>
    internal static System.Windows.Input.Key Pressed(System.Windows.Input.KeyEventArgs e)=>e.Key==System.Windows.Input.Key.ImeProcessed?e.ImeProcessedKey:e.Key;
    internal static Border CardOf(UIElement child,double padding=18)=>new(){Child=child,Background=Card,BorderBrush=Line,BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(8),Padding=new Thickness(padding)};
    internal static Border Keycap(string value)=>new(){Child=new TextBlock{Text=value,FontSize=11,Foreground=Muted,VerticalAlignment=VerticalAlignment.Center},Background=Page,CornerRadius=new CornerRadius(4),BorderBrush=Line,BorderThickness=new Thickness(1),Padding=new Thickness(7,4,7,4),VerticalAlignment=VerticalAlignment.Center};
    internal static Button Button(string title,Action action,string? glyph=null,string style="BaseButton")
    {
        var b=new Button {Style=(Style)Application.Current.FindResource(style)};
        if(glyph==null)b.Content=title;
        else {var row=new StackPanel{Orientation=Orientation.Horizontal};var icon=Icon(glyph);icon.Margin=new Thickness(0,0,8,0);row.Children.Add(icon);row.Children.Add(new TextBlock{Text=title,VerticalAlignment=VerticalAlignment.Center});b.Content=row;}
        AutomationProperties.SetName(b,title);b.Click+=(_,_)=>action();return b;
    }
    /// <summary>A text link in the accent colour. Its label is its own TextBlock, because the app-wide TextBlock style would otherwise paint it like body text.</summary>
    internal static Button Link(string title,Action action)
    {
        var label=new TextBlock {Text=title};label.SetResourceReference(TextBlock.ForegroundProperty,"AccentBrush");
        var b=Button(title,action,style:"QuietButton");b.Content=label;b.MinHeight=0;b.Padding=new Thickness(6,3,6,3);return b;
    }
    internal static Button IconButton(string glyph,string label,Action action,double size=34)
    {
        var b=Button(label,action,style:"EditorIconButton");var icon=Icon(glyph);b.Content=icon;BindIcon(icon,b);b.ToolTip=label;b.Width=size;b.Height=size;b.MinHeight=0;b.Padding=new Thickness(7);return b;
    }
    internal static void BindIcon(FrameworkElement icon,Control control)
    {
        if(icon is Viewbox {Child:System.Windows.Controls.Canvas canvas}) {
            foreach(var path in canvas.Children.OfType<Path>())path.SetBinding(Path.FillProperty,new Binding("Foreground"){Source=control});
        } else icon.SetBinding(TextBlock.ForegroundProperty,new Binding("Foreground"){Source=control});
    }
    internal static FrameworkElement Icon(string name,double size=20)
    {
        // Every icon is a drawn outline (Phosphor duotone or Snaplet's own tool drawings); a name without one is a programming error, never shown as text.
        if(!AppIcons.Paths.TryGetValue(name,out var data))throw new ArgumentException("아이콘이 없습니다: "+name,nameof(name));
        // Keep the original 256-unit design grid; never normalize glyphs by their ink bounds. Nonzero fill as in the SVG.
        var canvas=new System.Windows.Controls.Canvas {Width=AppIcons.Grid,Height=AppIcons.Grid};
        // Duotone: the tint goes under the outline in the same colour, so it follows the theme and hover states with it.
        if(AppIcons.Tints.TryGetValue(name,out var tint))canvas.Children.Add(Layer(tint,AppIcons.TintOpacity));
        canvas.Children.Add(Layer(data,1));
        return new Viewbox {Width=size,Height=size,Child=canvas,Stretch=Stretch.Uniform};
        static Path Layer(string data,double opacity)
        {
            var path=new Path {Data=Geometry.Parse("F1 "+data),Opacity=opacity};
            path.SetBinding(Path.FillProperty,new Binding("Foreground"){RelativeSource=new RelativeSource(RelativeSourceMode.FindAncestor,typeof(Control),1),FallbackValue=Text});
            return path;
        }
    }
    /// <summary>Two columns of dots that say "this can be dragged", inheriting the owner's foreground.</summary>
    internal static FrameworkElement Grip()
    {
        var dots=new GeometryGroup();
        for(int row=0;row<3;row++)for(int column=0;column<2;column++)dots.Children.Add(new EllipseGeometry(new Point(1.25+column*3.75,3+row*5),1.1,1.1));
        var path=new Path {Data=dots,Width=7,Height=14,Margin=new Thickness(2,0,2,0),VerticalAlignment=VerticalAlignment.Center,Opacity=.65};
        path.SetBinding(Path.FillProperty,new Binding("Foreground"){RelativeSource=new RelativeSource(RelativeSourceMode.FindAncestor,typeof(Control),1),FallbackValue=Text});
        return path;
    }
    internal static DockPanel Header(string title,string subtitle)
    {
        // Windows 11 type ramp: a 20 px semibold title and a 12 px caption.
        var row=new DockPanel{Margin=new Thickness(0,0,0,16)};var labels=new StackPanel();labels.Children.Add(Label(title,20,weight:FontWeights.SemiBold));
        if(!string.IsNullOrEmpty(subtitle))labels.Children.Add(new TextBlock{Text=subtitle,Foreground=Muted,FontSize=12,Margin=new Thickness(0,4,0,0),TextWrapping=TextWrapping.Wrap});
        row.Children.Add(labels);return row;
    }
    /// <summary>A menu row with a small picture before its label; a menu's icon column is too narrow for a thumbnail.</summary>
    internal static StackPanel Thumbnail(System.Windows.Media.Imaging.BitmapSource image,string label)
    {
        var row=new StackPanel {Orientation=Orientation.Horizontal};
        row.Children.Add(new Border {Width=44,Height=28,CornerRadius=new CornerRadius(3),ClipToBounds=true,Margin=new Thickness(0,1,10,1),Child=new Image {Source=image,Stretch=Stretch.UniformToFill}});
        row.Children.Add(new TextBlock {Text=label,VerticalAlignment=VerticalAlignment.Center});return row;
    }
    internal static void Exclude(Window w)=>w.SourceInitialized+=(_,_)=>Platform.Native.SetWindowDisplayAffinity(new WindowInteropHelper(w).Handle,0x11);
}
