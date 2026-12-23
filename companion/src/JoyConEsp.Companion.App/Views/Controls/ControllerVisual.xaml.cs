using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using JoyConEsp.Companion.Switch;

namespace JoyConEsp.Companion.App.Views.Controls;

/// <summary>
/// Vector drawing of a Pro Controller or Joy-Con. Pressed buttons light up in the
/// accent colour, stick caps follow the stick positions, and the body glows with rumble.
/// Optional brushes preview custom controller colours.
/// </summary>
public partial class ControllerVisual : UserControl
{
    public static readonly DependencyProperty ControllerTypeProperty = DependencyProperty.Register(
        nameof(ControllerType), typeof(ControllerType), typeof(ControllerVisual),
        new PropertyMetadata(ControllerType.Pro, (d, _) => ((ControllerVisual)d).UpdateType()));

    public static readonly DependencyProperty ButtonsProperty = DependencyProperty.Register(
        nameof(Buttons), typeof(SwitchButton), typeof(ControllerVisual),
        new PropertyMetadata(SwitchButton.None, (d, _) => ((ControllerVisual)d).UpdateButtons()));

    public static readonly DependencyProperty LeftStickProperty = DependencyProperty.Register(
        nameof(LeftStick), typeof(Point), typeof(ControllerVisual),
        new PropertyMetadata(default(Point), (d, _) => ((ControllerVisual)d).UpdateSticks()));

    public static readonly DependencyProperty RightStickProperty = DependencyProperty.Register(
        nameof(RightStick), typeof(Point), typeof(ControllerVisual),
        new PropertyMetadata(default(Point), (d, _) => ((ControllerVisual)d).UpdateSticks()));

    public static readonly DependencyProperty RumbleProperty = DependencyProperty.Register(
        nameof(Rumble), typeof(double), typeof(ControllerVisual),
        new PropertyMetadata(0.0, (d, _) => ((ControllerVisual)d).UpdateRumble()));

    public static readonly DependencyProperty BodyBrushProperty = DependencyProperty.Register(
        nameof(BodyBrush), typeof(Brush), typeof(ControllerVisual),
        new PropertyMetadata(null, (d, _) => ((ControllerVisual)d).UpdateColors()));

    public static readonly DependencyProperty ButtonsBrushProperty = DependencyProperty.Register(
        nameof(ButtonsBrush), typeof(Brush), typeof(ControllerVisual),
        new PropertyMetadata(null, (d, _) => ((ControllerVisual)d).UpdateColors()));

    public static readonly DependencyProperty LeftGripBrushProperty = DependencyProperty.Register(
        nameof(LeftGripBrush), typeof(Brush), typeof(ControllerVisual),
        new PropertyMetadata(null, (d, _) => ((ControllerVisual)d).UpdateColors()));

    public static readonly DependencyProperty RightGripBrushProperty = DependencyProperty.Register(
        nameof(RightGripBrush), typeof(Brush), typeof(ControllerVisual),
        new PropertyMetadata(null, (d, _) => ((ControllerVisual)d).UpdateColors()));

    // Default look: grey face, darker grips, dark buttons with light glyphs.
    private static readonly Brush DefaultFace = Frozen(0x57, 0x5A, 0x5F);
    private static readonly Brush DefaultGrip = Frozen(0x3B, 0x3D, 0x41);
    private static readonly Brush DefaultButton = Frozen(0x2E, 0x30, 0x34);
    private static readonly Brush LightGlyph = Frozen(0xD2, 0xD4, 0xD8);
    private static readonly Brush DarkGlyph = Frozen(0x26, 0x28, 0x2B);

    private readonly Dictionary<SwitchButton, Shape[]> _map;
    private readonly List<Shape> _allButtons;
    private readonly List<FrameworkElement> _glyphs;
    private readonly Dictionary<Shape, List<FrameworkElement>> _glyphsOn = new();
    private Brush _glyphBrush = LightGlyph;

    public ControllerVisual()
    {
        InitializeComponent();
        _map = new()
        {
            [SwitchButton.A] = [ProA, JrA],
            [SwitchButton.B] = [ProB, JrB],
            [SwitchButton.X] = [ProX, JrX],
            [SwitchButton.Y] = [ProY, JrY],
            [SwitchButton.L] = [ProL, JlL],
            [SwitchButton.R] = [ProR, JrR],
            [SwitchButton.ZL] = [ProZL, JlZL],
            [SwitchButton.ZR] = [ProZR, JrZR],
            [SwitchButton.Up] = [ProUp, JlUp],
            [SwitchButton.Down] = [ProDown, JlDown],
            [SwitchButton.Left] = [ProLeft, JlLeft],
            [SwitchButton.Right] = [ProRight, JlRight],
            [SwitchButton.Minus] = [ProMinus, JlMinus],
            [SwitchButton.Plus] = [ProPlus, JrPlus],
            [SwitchButton.Home] = [ProHome, JrHome],
            [SwitchButton.Capture] = [ProCapture, JlCapture],
            [SwitchButton.LeftStick] = [ProLStick, JlStick],
            [SwitchButton.RightStick] = [ProRStick, JrStick],
            [SwitchButton.LeftSL] = [JlSL],
            [SwitchButton.LeftSR] = [JlSR],
            [SwitchButton.RightSL] = [JrSL],
            [SwitchButton.RightSR] = [JrSR],
        };
        _allButtons = _map.Values.SelectMany(s => s).Distinct().ToList();
        _glyphs = new[] { ProCanvas, LeftCanvas, RightCanvas }
            .SelectMany(c => c.Children.OfType<FrameworkElement>())
            .Where(e => "glyph".Equals(e.Tag))
            .ToList();
        MapGlyphsToButtons();
        UpdateType();
        UpdateColors();
    }

    /// <summary>
    /// Finds the button each letter or symbol sits on (the topmost one under its centre), so it can
    /// switch to the text-on-accent colour while that button is pressed.
    /// </summary>
    private void MapGlyphsToButtons()
    {
        foreach (var canvas in new[] { ProCanvas, LeftCanvas, RightCanvas })
        {
            var children = canvas.Children.OfType<FrameworkElement>().ToList();
            foreach (var glyph in children.Where(e => "glyph".Equals(e.Tag)))
            {
                Point c = CentreOf(glyph);
                Shape? owner = null;
                foreach (var shape in children.OfType<Shape>().Where(_allButtons.Contains))
                {
                    if (BoundsOf(shape).Contains(c)) owner = shape; // later children are drawn on top
                }
                if (owner is null) continue;
                if (!_glyphsOn.TryGetValue(owner, out var list)) _glyphsOn[owner] = list = new();
                list.Add(glyph);
            }
        }
    }

    private static Rect BoundsOf(FrameworkElement e)
    {
        if (e is System.Windows.Shapes.Path p && double.IsNaN(Canvas.GetLeft(p))) return p.Data.Bounds;
        double left = Canvas.GetLeft(e), top = Canvas.GetTop(e);
        double h = double.IsNaN(e.Height) && e is TextBlock t ? t.FontSize * 1.33 : e.Height;
        return new Rect(double.IsNaN(left) ? 0 : left, double.IsNaN(top) ? 0 : top, e.Width, h);
    }

    private static Point CentreOf(FrameworkElement e)
    {
        Rect r = BoundsOf(e);
        return new Point(r.X + r.Width / 2, r.Y + r.Height / 2);
    }

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public ControllerType ControllerType
    {
        get => (ControllerType)GetValue(ControllerTypeProperty);
        set => SetValue(ControllerTypeProperty, value);
    }

    public SwitchButton Buttons
    {
        get => (SwitchButton)GetValue(ButtonsProperty);
        set => SetValue(ButtonsProperty, value);
    }

    /// <summary>Left stick, X right / Y up, each -1..1.</summary>
    public Point LeftStick
    {
        get => (Point)GetValue(LeftStickProperty);
        set => SetValue(LeftStickProperty, value);
    }

    public Point RightStick
    {
        get => (Point)GetValue(RightStickProperty);
        set => SetValue(RightStickProperty, value);
    }

    /// <summary>0..1.</summary>
    public double Rumble
    {
        get => (double)GetValue(RumbleProperty);
        set => SetValue(RumbleProperty, value);
    }

    public Brush? BodyBrush
    {
        get => (Brush?)GetValue(BodyBrushProperty);
        set => SetValue(BodyBrushProperty, value);
    }

    public Brush? ButtonsBrush
    {
        get => (Brush?)GetValue(ButtonsBrushProperty);
        set => SetValue(ButtonsBrushProperty, value);
    }

    public Brush? LeftGripBrush
    {
        get => (Brush?)GetValue(LeftGripBrushProperty);
        set => SetValue(LeftGripBrushProperty, value);
    }

    public Brush? RightGripBrush
    {
        get => (Brush?)GetValue(RightGripBrushProperty);
        set => SetValue(RightGripBrushProperty, value);
    }

    private void UpdateType()
    {
        if (ProCanvas is null) return;
        ProCanvas.Visibility = ControllerType == ControllerType.Pro ? Visibility.Visible : Visibility.Collapsed;
        LeftCanvas.Visibility = ControllerType == ControllerType.LeftJoyCon ? Visibility.Visible : Visibility.Collapsed;
        RightCanvas.Visibility = ControllerType == ControllerType.RightJoyCon ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateButtons()
    {
        if (_glyphs is null) return;
        var pressed = Buttons;
        foreach (var shape in _allButtons) SetIdle(shape);
        foreach (var g in _glyphs) SetGlyph(g, _glyphBrush);
        foreach (var (button, shapes) in _map)
        {
            if ((pressed & button) != button) continue;
            foreach (var s in shapes)
            {
                s.SetResourceReference(Shape.FillProperty, "AccentFillColorDefaultBrush");
                if (!_glyphsOn.TryGetValue(s, out var glyphs)) continue;
                foreach (var g in glyphs)
                {
                    if (g is TextBlock t) t.SetResourceReference(TextBlock.ForegroundProperty, "TextOnAccentFillColorPrimaryBrush");
                    else g.SetResourceReference(Shape.FillProperty, "TextOnAccentFillColorPrimaryBrush");
                }
            }
        }
    }

    private void SetIdle(Shape s) => s.Fill = ButtonsBrush ?? DefaultButton;

    private static void SetGlyph(FrameworkElement g, Brush brush)
    {
        if (g is TextBlock t) t.Foreground = brush;
        else if (g is Shape s) s.Fill = brush;
    }

    private void UpdateSticks()
    {
        const double travel = 11;
        var l = LeftStick;
        var r = RightStick;
        ProLStickT.X = l.X * travel;
        ProLStickT.Y = -l.Y * travel;
        ProRStickT.X = r.X * travel;
        ProRStickT.Y = -r.Y * travel;
        JlStickT.X = l.X * travel;
        JlStickT.Y = -l.Y * travel;
        JrStickT.X = r.X * travel;
        JrStickT.Y = -r.Y * travel;
    }

    private void UpdateRumble()
    {
        double o = Math.Clamp(Rumble, 0, 1);
        ProGlow.Opacity = o;
        JlGlow.Opacity = o;
        JrGlow.Opacity = o;
    }

    private void UpdateColors()
    {
        if (_glyphs is null) return;
        var face = BodyBrush ?? DefaultFace;
        ProFace.Fill = face;
        JlBody.Fill = face;
        JrBody.Fill = face;
        ProBodyPath.Fill = DefaultGrip;
        ProLeftGrip.Fill = LeftGripBrush ?? DefaultGrip;
        ProRightGrip.Fill = RightGripBrush ?? DefaultGrip;

        var buttons = ButtonsBrush ?? DefaultButton;
        ProDpadBg.Fill = buttons;
        // Letters and symbols stay readable on light custom button colours.
        _glyphBrush = IsLight(buttons) ? DarkGlyph : LightGlyph;
        UpdateButtons();
    }

    private static bool IsLight(Brush brush) =>
        brush is SolidColorBrush { Color: var c } && (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255 > 0.6;
}
