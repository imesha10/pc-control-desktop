using System.Windows;
using System.Windows.Media;
using PcControlDesktop.Interop;
using PcControlDesktop.Models;

namespace PcControlDesktop;

public static class ThemeManager
{
    public static AppThemeMode ActiveMode { get; private set; } = AppThemeMode.Auto;
    public static bool IsDarkMode { get; private set; } = true;
    public static bool IsMidnightOled { get; private set; }

    public static void ApplyTheme(ResourceDictionary resources, AppThemeMode mode)
    {
        ActiveMode = mode;
        bool dark = mode switch
        {
            AppThemeMode.Dark => true,
            AppThemeMode.Midnight => true,
            AppThemeMode.Light => false,
            _ => NativeMethods.IsSystemDarkMode()
        };

        IsDarkMode = dark;
        IsMidnightOled = mode == AppThemeMode.Midnight;

        if (IsMidnightOled)
        {
            // Deep obsidian OLED-style high-contrast palette (matches Android PC Control AMOLED aesthetic)
            SetBrush(resources, "WindowTintBrush", "#FF05080F");
            SetBrush(resources, "CardFillBrush", "#FF0D131F");
            SetBrush(resources, "CardHoverBrush", "#FF141D2E");
            SetBrush(resources, "CardBorderBrush", "#24FFFFFF");
            SetBrush(resources, "CardTopHighlightBrush", "#337DD3FC");
            SetBrush(resources, "SubtleSurfaceBrush", "#FF080C15");
            SetBrush(resources, "InputFillBrush", "#FF090E18");
            SetBrush(resources, "InputBorderBrush", "#2BFFFFFF");
            SetBrush(resources, "InputFocusBorderBrush", "#38BDF8");
            SetBrush(resources, "DividerBrush", "#18FFFFFF");

            SetBrush(resources, "NavBarBgBrush", "#FF0B101B");
            SetBrush(resources, "NavPillActiveBgBrush", "#2638BDF8");
            SetBrush(resources, "NavPillActiveBorderBrush", "#5538BDF8");
            SetBrush(resources, "NavPillHoverBgBrush", "#16FFFFFF");

            SetBrush(resources, "TextPrimaryBrush", "#F8FAFC");
            SetBrush(resources, "TextSecondaryBrush", "#94A3B8");
            SetBrush(resources, "TextMutedBrush", "#64748B");

            SetBrush(resources, "SecondaryBtnFillBrush", "#1AFFFFFF");
            SetBrush(resources, "SecondaryBtnHoverBrush", "#2CFFFFFF");
            SetBrush(resources, "SecondaryBtnPressedBrush", "#12FFFFFF");
            SetBrush(resources, "SecondaryBtnBorderBrush", "#24FFFFFF");

            SetBrush(resources, "ChipFillBrush", "#1F38BDF8");
            SetBrush(resources, "ChipHoverBrush", "#3638BDF8");
            SetBrush(resources, "ChipTextBrush", "#7DD3FC");

            SetBrush(resources, "OnlineAccentBrush", "#34D399");
            SetBrush(resources, "OnlineBgBrush", "#2210B981");
            SetBrush(resources, "OnlineBorderBrush", "#5010B981");

            SetBrush(resources, "BootingAccentBrush", "#FBBF24");
            SetBrush(resources, "BootingBgBrush", "#22F59E0B");
            SetBrush(resources, "BootingBorderBrush", "#50F59E0B");

            SetBrush(resources, "SleepAccentBrush", "#A5B4FC");
            SetBrush(resources, "SleepBgBrush", "#206366F1");
            SetBrush(resources, "SleepBorderBrush", "#48818CF8");

            SetBrush(resources, "DangerAccentBrush", "#FB7185");
            SetBrush(resources, "DangerBgBrush", "#22F43F5E");
            SetBrush(resources, "DangerBorderBrush", "#50FB7185");

            SetBrush(resources, "OfflineAccentBrush", "#94A3B8");
            SetBrush(resources, "OfflineBgBrush", "#1F64748B");
            SetBrush(resources, "OfflineBorderBrush", "#3B94A3B8");

            SetBrush(resources, "ToggleOffTrackBrush", "#1E293B");
            SetBrush(resources, "ToggleOnTrackBrush", "#0EA5E9");
            SetBrush(resources, "ToggleThumbBrush", "#FFFFFF");

            SetBrush(resources, "MenuBackgroundBrush", "#F70C121E");
            SetBrush(resources, "MenuBorderBrush", "#34FFFFFF");
            SetBrush(resources, "MenuItemHoverBrush", "#22FFFFFF");
            SetBrush(resources, "LogBgBrush", "#FF070A12");
        }
        else if (dark)
        {
            // Native Windows 11 Mica Dark with crisp translucent Fluent glass cards
            SetBrush(resources, "WindowTintBrush", "#280B101C");
            SetBrush(resources, "CardFillBrush", "#CC161E2C");
            SetBrush(resources, "CardHoverBrush", "#DF1E283B");
            SetBrush(resources, "CardBorderBrush", "#22FFFFFF");
            SetBrush(resources, "CardTopHighlightBrush", "#2BFFFFFF");
            SetBrush(resources, "SubtleSurfaceBrush", "#B00F1522");
            SetBrush(resources, "InputFillBrush", "#CC0D121E");
            SetBrush(resources, "InputBorderBrush", "#2CFFFFFF");
            SetBrush(resources, "InputFocusBorderBrush", "#38BDF8");
            SetBrush(resources, "DividerBrush", "#1AFFFFFF");

            SetBrush(resources, "NavBarBgBrush", "#BF101624");
            SetBrush(resources, "NavPillActiveBgBrush", "#2838BDF8");
            SetBrush(resources, "NavPillActiveBorderBrush", "#5238BDF8");
            SetBrush(resources, "NavPillHoverBgBrush", "#18FFFFFF");

            SetBrush(resources, "TextPrimaryBrush", "#F8FAFC");
            SetBrush(resources, "TextSecondaryBrush", "#94A3B8");
            SetBrush(resources, "TextMutedBrush", "#64748B");

            SetBrush(resources, "SecondaryBtnFillBrush", "#20FFFFFF");
            SetBrush(resources, "SecondaryBtnHoverBrush", "#32FFFFFF");
            SetBrush(resources, "SecondaryBtnPressedBrush", "#16FFFFFF");
            SetBrush(resources, "SecondaryBtnBorderBrush", "#26FFFFFF");

            SetBrush(resources, "ChipFillBrush", "#1F38BDF8");
            SetBrush(resources, "ChipHoverBrush", "#3638BDF8");
            SetBrush(resources, "ChipTextBrush", "#7DD3FC");

            SetBrush(resources, "OnlineAccentBrush", "#34D399");
            SetBrush(resources, "OnlineBgBrush", "#2210B981");
            SetBrush(resources, "OnlineBorderBrush", "#5010B981");

            SetBrush(resources, "BootingAccentBrush", "#FBBF24");
            SetBrush(resources, "BootingBgBrush", "#22F59E0B");
            SetBrush(resources, "BootingBorderBrush", "#50F59E0B");

            SetBrush(resources, "SleepAccentBrush", "#A5B4FC");
            SetBrush(resources, "SleepBgBrush", "#206366F1");
            SetBrush(resources, "SleepBorderBrush", "#48818CF8");

            SetBrush(resources, "DangerAccentBrush", "#FB7185");
            SetBrush(resources, "DangerBgBrush", "#22F43F5E");
            SetBrush(resources, "DangerBorderBrush", "#50FB7185");

            SetBrush(resources, "OfflineAccentBrush", "#94A3B8");
            SetBrush(resources, "OfflineBgBrush", "#1F64748B");
            SetBrush(resources, "OfflineBorderBrush", "#3B94A3B8");

            SetBrush(resources, "ToggleOffTrackBrush", "#334155");
            SetBrush(resources, "ToggleOnTrackBrush", "#0EA5E9");
            SetBrush(resources, "ToggleThumbBrush", "#FFFFFF");

            SetBrush(resources, "MenuBackgroundBrush", "#F2151C2A");
            SetBrush(resources, "MenuBorderBrush", "#30FFFFFF");
            SetBrush(resources, "MenuItemHoverBrush", "#22FFFFFF");
            SetBrush(resources, "LogBgBrush", "#CC0B0F18");
        }
        else
        {
            // Native Windows 11 Mica Light with crisp frosted white cards
            SetBrush(resources, "WindowTintBrush", "#26F8FAFC");
            SetBrush(resources, "CardFillBrush", "#E8FFFFFF");
            SetBrush(resources, "CardHoverBrush", "#F8FFFFFF");
            SetBrush(resources, "CardBorderBrush", "#1C0F172A");
            SetBrush(resources, "CardTopHighlightBrush", "#CCFFFFFF");
            SetBrush(resources, "SubtleSurfaceBrush", "#CCF1F5F9");
            SetBrush(resources, "InputFillBrush", "#F6FFFFFF");
            SetBrush(resources, "InputBorderBrush", "#2C0F172A");
            SetBrush(resources, "InputFocusBorderBrush", "#0284C7");
            SetBrush(resources, "DividerBrush", "#140F172A");

            SetBrush(resources, "NavBarBgBrush", "#D8E2E8F0");
            SetBrush(resources, "NavPillActiveBgBrush", "#FFFFFFFF");
            SetBrush(resources, "NavPillActiveBorderBrush", "#280284C7");
            SetBrush(resources, "NavPillHoverBgBrush", "#77FFFFFF");

            SetBrush(resources, "TextPrimaryBrush", "#0F172A");
            SetBrush(resources, "TextSecondaryBrush", "#475569");
            SetBrush(resources, "TextMutedBrush", "#64748B");

            SetBrush(resources, "SecondaryBtnFillBrush", "#D8FFFFFF");
            SetBrush(resources, "SecondaryBtnHoverBrush", "#FFE2E8F0");
            SetBrush(resources, "SecondaryBtnPressedBrush", "#FFCBD5E1");
            SetBrush(resources, "SecondaryBtnBorderBrush", "#240F172A");

            SetBrush(resources, "ChipFillBrush", "#180284C7");
            SetBrush(resources, "ChipHoverBrush", "#2B0284C7");
            SetBrush(resources, "ChipTextBrush", "#0369A1");

            SetBrush(resources, "OnlineAccentBrush", "#059669");
            SetBrush(resources, "OnlineBgBrush", "#1C10B981");
            SetBrush(resources, "OnlineBorderBrush", "#44059669");

            SetBrush(resources, "BootingAccentBrush", "#D97706");
            SetBrush(resources, "BootingBgBrush", "#1CF59E0B");
            SetBrush(resources, "BootingBorderBrush", "#44D97706");

            SetBrush(resources, "SleepAccentBrush", "#4F46E5");
            SetBrush(resources, "SleepBgBrush", "#186366F1");
            SetBrush(resources, "SleepBorderBrush", "#404F46E5");

            SetBrush(resources, "DangerAccentBrush", "#E11D48");
            SetBrush(resources, "DangerBgBrush", "#18E11D48");
            SetBrush(resources, "DangerBorderBrush", "#40E11D48");

            SetBrush(resources, "OfflineAccentBrush", "#64748B");
            SetBrush(resources, "OfflineBgBrush", "#1864748B");
            SetBrush(resources, "OfflineBorderBrush", "#3064748B");

            SetBrush(resources, "ToggleOffTrackBrush", "#CBD5E1");
            SetBrush(resources, "ToggleOnTrackBrush", "#0284C7");
            SetBrush(resources, "ToggleThumbBrush", "#FFFFFF");

            SetBrush(resources, "MenuBackgroundBrush", "#F5FFFFFF");
            SetBrush(resources, "MenuBorderBrush", "#260F172A");
            SetBrush(resources, "MenuItemHoverBrush", "#120F172A");
            SetBrush(resources, "LogBgBrush", "#E6F1F5F9");
        }
    }

    private static void SetBrush(ResourceDictionary resources, string key, string hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        resources[key] = brush;
    }
}
