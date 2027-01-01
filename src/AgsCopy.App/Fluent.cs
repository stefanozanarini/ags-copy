using System.Windows;
using System.Windows.Media;

namespace AgsCopy.App;

/// <summary>
/// A line icon in front of a button's or menu item's text: a glyph of Segoe Fluent Icons
/// (Windows 11), falling back to Segoe MDL2 Assets (Windows 10). The styles in App.xaml draw it.
/// </summary>
public static class Fluent
{
    public static readonly FontFamily Font = new("Segoe Fluent Icons, Segoe MDL2 Assets");

    public static readonly DependencyProperty GlyphProperty = DependencyProperty.RegisterAttached(
        "Glyph", typeof(string), typeof(Fluent), new FrameworkPropertyMetadata(null));

    public static string? GetGlyph(DependencyObject o) => (string?)o.GetValue(GlyphProperty);
    public static void SetGlyph(DependencyObject o, string? value) => o.SetValue(GlyphProperty, value);

    /// <summary>True: the button shows its icon only, its text stays in the tooltip (narrow windows).</summary>
    public static readonly DependencyProperty CompactProperty = DependencyProperty.RegisterAttached(
        "Compact", typeof(bool), typeof(Fluent), new FrameworkPropertyMetadata(false));

    public static bool GetCompact(DependencyObject o) => (bool)o.GetValue(CompactProperty);
    public static void SetCompact(DependencyObject o, bool value) => o.SetValue(CompactProperty, value);
}
