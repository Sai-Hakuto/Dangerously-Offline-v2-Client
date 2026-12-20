using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using System.Globalization;
using System.Windows.Data;

namespace DangerouslyOffline.Launcher;

internal static class BpTheme
{
    private static readonly (string Key, string Light, string Dark)[] Tokens =
    [
        ("Canvas","#EBEFF6","#0A0E15"),("Surface","#FFFFFF","#131924"),("Raised","#F5F7FB","#1A2130"),
        ("Hover","#EEF3FB","#222B3B"),("Pressed","#E2EAF7","#2A3447"),("Stroke","#E1E7F0","#263043"),
        ("Text","#0F172A","#F1F5F9"),("Secondary","#5A6A82","#9AA8BC"),("Tertiary","#94A3B8","#5F6E85"),
        ("Accent","#1677F0","#3D8EFF"),("AccentHover","#0E66D8","#5B9FFF"),("AccentPressed","#0A55B8","#2F7AE6"),
        ("AccentSoft","#E7F0FE","#15284A"),("Danger","#D23B3B","#FF6B6B"),("Warning","#B7791F","#F6C453"),
        ("Success","#16A34A","#4ADE80")
    ];
    public static void Apply(ResourceDictionary resources, bool? dark = null)
    {
        if (dark is null)
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            dark = key?.GetValue("AppsUseLightTheme") is int light && light == 0;
        }
        foreach (var (name, light, night) in Tokens)
        {
            var color = (Color)ColorConverter.ConvertFromString(dark.Value ? night : light);
            resources[name + "Color"] = color; resources[name + "Brush"] = new SolidColorBrush(color);
        }
    }
}

public sealed class HalfRadiusConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => new CornerRadius(value is double height ? Math.Max(0,height/2) : 17);
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
