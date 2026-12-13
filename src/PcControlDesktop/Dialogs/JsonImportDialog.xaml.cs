using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using PcControlDesktop.Interop;

namespace PcControlDesktop.Dialogs;

public partial class JsonImportDialog : Window
{
    public string RawJson { get; private set; } = string.Empty;

    public JsonImportDialog()
    {
        InitializeComponent();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource hs && hs.CompositionTarget is not null)
            hs.CompositionTarget.BackgroundColor = Colors.Transparent;
        NativeMethods.ApplyWindows11Backdrop(this, ThemeManager.IsDarkMode, useAcrylic: false, midnightOled: ThemeManager.IsMidnightOled);
    }

    private void OnPasteClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Clipboard.ContainsText())
                JsonInputBox.Text = Clipboard.GetText();
        }
        catch { }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OnImportClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(JsonInputBox.Text))
        {
            MessageBox.Show(this, "Paste a JSON config first.", "Empty Input", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        RawJson = JsonInputBox.Text;
        DialogResult = true;
        Close();
    }
}
