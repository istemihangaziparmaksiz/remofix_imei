using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using ImeiStudio.Services;

namespace ImeiStudio.Converters
{
    internal static class FrozenPalette
    {
        private static SolidColorBrush Freeze(string hex)
        {
            var brush = (SolidColorBrush)new BrushConverter().ConvertFrom(hex)!;
            brush.Freeze();
            return brush;
        }

        // Dark Backgrounds
        public static readonly SolidColorBrush DarkSuccessBg = Freeze("#052E16");
        public static readonly SolidColorBrush DarkDangerBg = Freeze("#2A0A0E");
        public static readonly SolidColorBrush DarkWarningBg = Freeze("#291503");
        public static readonly SolidColorBrush DarkNeutralBg = Freeze("#18181C");
        public static readonly SolidColorBrush DarkDefaultBg = Freeze("#16161A");

        // Light Backgrounds
        public static readonly SolidColorBrush LightSuccessBg = Freeze("#ECFDF5");
        public static readonly SolidColorBrush LightDangerBg = Freeze("#FEF2F2");
        public static readonly SolidColorBrush LightWarningBg = Freeze("#FFFBEB");
        public static readonly SolidColorBrush LightDefaultBg = Freeze("#F4F4F5");

        // Dark Foregrounds
        public static readonly SolidColorBrush DarkSuccessFg = Freeze("#34D399");
        public static readonly SolidColorBrush DarkDangerFg = Freeze("#F87171");
        public static readonly SolidColorBrush DarkWarningFg = Freeze("#FBBF24");
        public static readonly SolidColorBrush DarkNeutralFg = Freeze("#A1A1AA");
        public static readonly SolidColorBrush DarkDefaultFg = Freeze("#E4E4E7");

        // Light Foregrounds
        public static readonly SolidColorBrush LightSuccessFg = Freeze("#065F46");
        public static readonly SolidColorBrush LightDangerFg = Freeze("#991B1B");
        public static readonly SolidColorBrush LightWarningFg = Freeze("#92400E");
        public static readonly SolidColorBrush LightNeutralFg = Freeze("#52525B");
        public static readonly SolidColorBrush LightDefaultFg = Freeze("#18181B");

        // Dark Borders
        public static readonly SolidColorBrush DarkSuccessBorder = Freeze("#065F46");
        public static readonly SolidColorBrush DarkDangerBorder = Freeze("#7F1D1D");
        public static readonly SolidColorBrush DarkWarningBorder = Freeze("#78350F");
        public static readonly SolidColorBrush DarkNeutralBorder = Freeze("#27272A");
        public static readonly SolidColorBrush DarkDefaultBorder = Freeze("#27272E");

        // Light Borders
        public static readonly SolidColorBrush LightSuccessBorder = Freeze("#A7F3D0");
        public static readonly SolidColorBrush LightDangerBorder = Freeze("#FECACA");
        public static readonly SolidColorBrush LightWarningBorder = Freeze("#FDE68A");
        public static readonly SolidColorBrush LightDefaultBorder = Freeze("#E4E4E7");
    }

    public class CategoryToBackgroundConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            string cat = (value?.ToString() ?? "").ToUpperInvariant();
            bool isDark = ThemeService.IsDarkTheme;

            if (isDark)
            {
                return cat switch
                {
                    "KAYITLI" => FrozenPalette.DarkSuccessBg,
                    "KAYIT_DISI" or "KAYITSIZ" => FrozenPalette.DarkDangerBg,
                    "KOPYALANMIS" or "KLON" => FrozenPalette.DarkWarningBg,
                    "SAVCILIK_KAPATILMIS" or "CALINTI" => FrozenPalette.DarkDangerBg,
                    "KULLANILMAYAN_KAPATILMIS" => FrozenPalette.DarkNeutralBg,
                    _ => FrozenPalette.DarkDefaultBg
                };
            }

            return cat switch
            {
                "KAYITLI" => FrozenPalette.LightSuccessBg,
                "KAYIT_DISI" or "KAYITSIZ" => FrozenPalette.LightDangerBg,
                "KOPYALANMIS" or "KLON" => FrozenPalette.LightWarningBg,
                "SAVCILIK_KAPATILMIS" or "CALINTI" => FrozenPalette.LightDangerBg,
                _ => FrozenPalette.LightDefaultBg
            };
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotImplementedException();
    }

    public class CategoryToForegroundConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            string cat = (value?.ToString() ?? "").ToUpperInvariant();
            bool isDark = ThemeService.IsDarkTheme;

            if (isDark)
            {
                return cat switch
                {
                    "KAYITLI" => FrozenPalette.DarkSuccessFg,
                    "KAYIT_DISI" or "KAYITSIZ" => FrozenPalette.DarkDangerFg,
                    "KOPYALANMIS" or "KLON" => FrozenPalette.DarkWarningFg,
                    "SAVCILIK_KAPATILMIS" or "CALINTI" => FrozenPalette.DarkDangerFg,
                    "KULLANILMAYAN_KAPATILMIS" => FrozenPalette.DarkNeutralFg,
                    _ => FrozenPalette.DarkDefaultFg
                };
            }

            return cat switch
            {
                "KAYITLI" => FrozenPalette.LightSuccessFg,
                "KAYIT_DISI" or "KAYITSIZ" => FrozenPalette.LightDangerFg,
                "KOPYALANMIS" or "KLON" => FrozenPalette.LightWarningFg,
                "SAVCILIK_KAPATILMIS" or "CALINTI" => FrozenPalette.LightDangerFg,
                "KULLANILMAYAN_KAPATILMIS" => FrozenPalette.LightNeutralFg,
                _ => FrozenPalette.LightDefaultFg
            };
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotImplementedException();
    }

    public class CategoryToBorderConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            string cat = (value?.ToString() ?? "").ToUpperInvariant();
            bool isDark = ThemeService.IsDarkTheme;

            if (isDark)
            {
                return cat switch
                {
                    "KAYITLI" => FrozenPalette.DarkSuccessBorder,
                    "KAYIT_DISI" or "KAYITSIZ" => FrozenPalette.DarkDangerBorder,
                    "KOPYALANMIS" or "KLON" => FrozenPalette.DarkWarningBorder,
                    "SAVCILIK_KAPATILMIS" or "CALINTI" => FrozenPalette.DarkDangerBorder,
                    "KULLANILMAYAN_KAPATILMIS" => FrozenPalette.DarkNeutralBorder,
                    _ => FrozenPalette.DarkDefaultBorder
                };
            }

            return cat switch
            {
                "KAYITLI" => FrozenPalette.LightSuccessBorder,
                "KAYIT_DISI" or "KAYITSIZ" => FrozenPalette.LightDangerBorder,
                "KOPYALANMIS" or "KLON" => FrozenPalette.LightWarningBorder,
                "SAVCILIK_KAPATILMIS" or "CALINTI" => FrozenPalette.LightDangerBorder,
                _ => FrozenPalette.LightDefaultBorder
            };
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotImplementedException();
    }
}
