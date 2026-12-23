using System.Collections;
using System.Windows;
using System.Windows.Controls;

namespace JoyConEsp.Companion.App.Views.Controls;

/// <summary>The four player LEDs as the Switch sets them (solid or flashing).</summary>
public partial class PlayerLights : UserControl
{
    public static readonly DependencyProperty LedsProperty = DependencyProperty.Register(
        nameof(Leds), typeof(IEnumerable), typeof(PlayerLights), new PropertyMetadata(null));

    public PlayerLights() => InitializeComponent();

    public IEnumerable? Leds
    {
        get => (IEnumerable?)GetValue(LedsProperty);
        set => SetValue(LedsProperty, value);
    }
}
