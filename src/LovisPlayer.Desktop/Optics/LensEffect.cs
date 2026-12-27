using System.Windows.Media.Effects;
using System.Windows.Media.Media3D;

namespace LovisPlayer.Desktop.Controls;

/// <summary>Shader registers are shared with Optics/Lens.hlsl. No screen or player surface
/// can be passed to this effect. Its input is a cropped library visual.</summary>
internal sealed class LensEffect : ShaderEffect
{
    // The viewport is slightly larger than the pane. Compress it into the same
    // input texture so the bevel can see adjacent pixels without allocating a
    // second sampler or a larger effect surface.
    internal const double Overscan = 12;

    private static readonly PixelShader Shader = LoadShader();
    private static readonly DependencyProperty InputProperty = RegisterPixelShaderSamplerProperty(
        "Input", typeof(LensEffect), 0, SamplingMode.Bilinear);
    private static readonly DependencyProperty ShapeProperty = Register("Shape", 0);
    private static readonly DependencyProperty OpticsProperty = Register("Optics", 1);
    private static readonly DependencyProperty LightProperty = Register("Light", 2);
    private static readonly DependencyProperty ProfileProperty = Register("Profile", 3);

    private static DependencyProperty Register(string name, int index) =>
        DependencyProperty.Register(name, typeof(Point4D), typeof(LensEffect),
            new UIPropertyMetadata(new Point4D(), PixelShaderConstantCallback(index)));

    private static PixelShader LoadShader()
    {
        var shader = new PixelShader { UriSource = new Uri("pack://application:,,,/LovisPlayer;component/Optics/Lens.ps") };
        shader.Freeze();
        return shader;
    }

    public LensEffect()
    {
        PixelShader = Shader;
        UpdateShaderValue(InputProperty);
        UpdateShaderValue(ShapeProperty);
        UpdateShaderValue(OpticsProperty);
        UpdateShaderValue(LightProperty);
        UpdateShaderValue(ProfileProperty);
    }

    public void Illuminate(double x, double y)
    {
        var light = (Point4D)GetValue(LightProperty);
        light.X = x;
        light.Y = y;
        SetValue(LightProperty, light);
    }

    public void Dim() => Illuminate(-4, -4);

    public void Shape(Size size, double radius, bool wide)
    {
        // Preserve the rounded layout clip. The shoulder extends subtly past
        // the corner radius, with a flat optical center on elongated controls.
        double half = Math.Min(size.Width, size.Height) * .5;
        double bevel = Math.Min(half, Math.Clamp(radius * 1.3 + 1.5, 5, 22));
        double dx = 1 / (size.Width + 2 * Overscan), dy = 1 / (size.Height + 2 * Overscan);
        // The derivative of s²(56s - 46) bottoms out at -12.60. Reducing
        // strength on narrow bevels prevents the sampled image from folding
        // back on itself when the control shrinks.
        double strength = Math.Min(1, bevel / 15);
        SetValue(ShapeProperty, new Point4D(size.Width, size.Height, bevel, 1 / bevel));
        SetValue(OpticsProperty, new Point4D(dx, dy, strength, wide ? 3.6 : 2.1));
        SetValue(LightProperty, new Point4D(-4, -4, wide ? .91 : .98, wide ? .66 : .49));
        // A mild magnification, capped at 2.5 DIP per edge even on a tall rail.
        SetValue(ProfileProperty, new Point4D(size.Width * .5 - bevel, size.Height * .5 - bevel,
            (size.Width - Math.Min(5, size.Width * .055)) * dx,
            (size.Height - Math.Min(5, size.Height * .055)) * dy));
    }
}
