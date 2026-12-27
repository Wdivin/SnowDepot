using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;

namespace SnowDepot.App;

/// <summary>Объёмная кнопка: приподнимается под указателем и вдавливается при нажатии. Внешний вид задаёт шаблон.</summary>
sealed class RaisedButton : Button
{
    /// <summary>Высота нижней грани, видимой в покое.</summary>
    public const double Edge = 5;

    /// <summary>Сдвиг лицевой части по вертикали.</summary>
    public static readonly DependencyProperty OffsetProperty =
        DependencyProperty.Register(nameof(Offset), typeof(double), typeof(RaisedButton), new PropertyMetadata(0d));

    /// <summary>Увеличение значка.</summary>
    public static readonly DependencyProperty ZoomProperty =
        DependencyProperty.Register(nameof(Zoom), typeof(double), typeof(RaisedButton), new PropertyMetadata(1d));

    public double Offset { get => (double)GetValue(OffsetProperty); set => SetValue(OffsetProperty, value); }
    public double Zoom { get => (double)GetValue(ZoomProperty); set => SetValue(ZoomProperty, value); }

    /// <summary>В Windows можно отключить анимацию. Тогда кнопка меняет только цвет.</summary>
    internal static Func<bool> Animated { get; set; } = () => SystemParameters.ClientAreaAnimation;

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == IsMouseOverProperty || e.Property == IsPressedProperty || e.Property == IsEnabledProperty) Move();
    }

    void Move()
    {
        var (offset, zoom) = Target(IsEnabled && Animated(), IsMouseOver, IsPressed);
        BeginAnimation(OffsetProperty, new DoubleAnimation(offset, TimeSpan.FromMilliseconds(100)));
        BeginAnimation(ZoomProperty, new DoubleAnimation(zoom, TimeSpan.FromMilliseconds(100)));
    }

    internal static (double Offset, double Zoom) Target(bool moves, bool over, bool pressed) =>
        !moves ? (0, 1) : pressed ? (Edge - 1, 1) : over ? (-2, 1.1) : (0, 1);
}
