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

    private readonly Dictionary<SwitchButton, Shape[]> _map;
    private readonly List<Shape> _allButtons;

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
        UpdateType();
        UpdateButtons();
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
        if (_map is null) return;
        var pressed = Buttons;
        foreach (var shape in _allButtons) SetIdle(shape);
        foreach (var (button, shapes) in _map)
        {
            if ((pressed & button) != button) continue;
            foreach (var s in shapes) s.SetResourceReference(Shape.FillProperty, "AccentFillColorDefaultBrush");
        }
    }

    private void SetIdle(Shape s)
    {
        if (ButtonsBrush is { } b) s.Fill = b;
        else s.SetResourceReference(Shape.FillProperty, "ControlStrongFillColorDefaultBrush");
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
        foreach (var body in new Shape[] { ProBodyPath, JlBody, JrBody })
        {
            if (BodyBrush is { } bb) body.Fill = bb;
            else body.SetResourceReference(Shape.FillProperty, "CardBackgroundFillColorSecondaryBrush");
        }
        ProLeftGrip.Fill = LeftGripBrush ?? Brushes.Transparent;
        ProRightGrip.Fill = RightGripBrush ?? Brushes.Transparent;
        UpdateButtons();
    }
}
