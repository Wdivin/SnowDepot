using System.Windows;
using System.Windows.Media;

namespace SnowDepot.App;

/// <summary>Снежные горы на кнопке «Играть». Прижаты к правому нижнему углу и не заходят под текст.</summary>
sealed class MountainArt : FrameworkElement
{
    const double DrawingWidth = 440;
    const double DrawingHeight = 84;
    const double Fade = 90;

    static readonly Geometry Ridge = Shape("M60,84 L152,34 L190,54 L260,12 L326,52 L364,30 L440,70 L440,84 Z");
    static readonly Geometry Snow = Shape(
        "M260,12 L232,29 L246,33 L257,27 L270,37 L280,28 L292,31 Z " +
        "M152,34 L134,44 L146,46 L154,42 L164,47 L169,43 Z " +
        "M364,30 L348,39 L359,42 L367,38 L378,43 L385,41 Z " +
        "M0,84 L120,62 L200,74 L320,58 L440,76 L440,84 Z");
    static readonly (double X, double Y, double Radius)[] Flakes =
        [(90, 22, 1.6), (132, 12, 1.3), (200, 20, 1.7), (320, 16, 1.5), (400, 14, 1.7), (420, 42, 1.4), (60, 48, 1.4), (212, 6, 1.2)];

    static readonly Brush Far = Paint(0x48);
    static readonly Brush White = Paint(0xE8);

    /// <summary>Скругление правых углов, как у самой кнопки.</summary>
    public double Radius { get; set; }

    protected override void OnRender(DrawingContext context)
    {
        if (ActualWidth <= Fade || ActualHeight <= 0) return;
        // Левый край рисунка скруглять не нужно, поэтому рамка выходит за него.
        context.PushClip(new RectangleGeometry(new Rect(-2 * Radius, 0, ActualWidth + 2 * Radius, ActualHeight), Radius, Radius));
        context.PushClip(new RectangleGeometry(new Rect(0, 0, ActualWidth, ActualHeight)));
        var scale = ActualHeight / DrawingHeight;
        // Рядом с длинным названием рисунок не помещается целиком: край исчезает плавно.
        var hidden = DrawingWidth * scale - ActualWidth;
        var fade = Math.Min(Fade, hidden * 1.5);
        var cut = fade > 0;
        if (cut) context.PushOpacityMask(new LinearGradientBrush(Colors.Transparent, Colors.Black, new Point(0, 0), new Point(fade, 0)) { MappingMode = BrushMappingMode.Absolute });
        context.PushTransform(new MatrixTransform(scale, 0, 0, scale, ActualWidth - DrawingWidth * scale, 0));
        context.DrawGeometry(Far, null, Ridge);
        context.DrawGeometry(White, null, Snow);
        foreach (var (x, y, radius) in Flakes) context.DrawEllipse(White, null, new Point(x, y), radius, radius);
        for (var i = 0; i < (cut ? 4 : 3); i++) context.Pop();
    }

    static Geometry Shape(string path)
    {
        var shape = Geometry.Parse(path);
        shape.Freeze();
        return shape;
    }

    static SolidColorBrush Paint(byte alpha)
    {
        var brush = new SolidColorBrush(Color.FromArgb(alpha, 255, 255, 255));
        brush.Freeze();
        return brush;
    }
}
