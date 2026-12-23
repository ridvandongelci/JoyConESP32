using System.Windows;
using System.Windows.Controls;

namespace JoyConEsp.Companion.App.Views.Controls;

/// <summary>A stick position preview: a dot inside a circle. X right, Y down, each -1..1.</summary>
public partial class StickDot : UserControl
{
    public static readonly DependencyProperty XProperty = DependencyProperty.Register(
        nameof(X), typeof(double), typeof(StickDot), new PropertyMetadata(0.0, (d, _) => ((StickDot)d).Update()));

    public static readonly DependencyProperty YProperty = DependencyProperty.Register(
        nameof(Y), typeof(double), typeof(StickDot), new PropertyMetadata(0.0, (d, _) => ((StickDot)d).Update()));

    public StickDot()
    {
        InitializeComponent();
        SizeChanged += (_, _) => Update();
    }

    public double X
    {
        get => (double)GetValue(XProperty);
        set => SetValue(XProperty, value);
    }

    public double Y
    {
        get => (double)GetValue(YProperty);
        set => SetValue(YProperty, value);
    }

    private void Update()
    {
        double r = Math.Max(0, ActualWidth / 2 - 10);
        DotT.X = Math.Clamp(X, -1, 1) * r;
        DotT.Y = Math.Clamp(Y, -1, 1) * r;
    }
}
