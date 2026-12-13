using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using PcControlDesktop.Interop;
using PcControlDesktop.Models;

namespace PcControlDesktop.Dialogs;

public partial class ScriptEditorDialog : Window
{
    private readonly ManagedScriptService _source;
    public ManagedScriptService? Result { get; private set; }

    public ScriptEditorDialog(ManagedScriptService initial, bool isEdit)
    {
        InitializeComponent();
        _source = initial;

        DialogTitleText.Text = isEdit ? $"Edit {initial.DisplayName}" : "Add App / Script Launcher";
        DisplayNameBox.Text = initial.DisplayName;
        WorkDirBox.Text = initial.WorkingDirectory;
        StartCommandBox.Text = initial.StartCommand;
        ProcessNameBox.Text = initial.ProcessName;
        CmdMatchBox.Text = initial.ProcessCommandMatch;
        ScriptGlobBox.Text = initial.ScriptGlob;
        StopCmdBox.Text = initial.StopCommand;
        HealthUrlBox.Text = initial.LocalHealthUrl;
        PropsUrlBox.Text = initial.LocalPropsUrl;
        PinToHomeCheck.IsChecked = initial.PinnedToHome;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource hs && hs.CompositionTarget is not null)
            hs.CompositionTarget.BackgroundColor = Colors.Transparent;
        NativeMethods.ApplyWindows11Backdrop(this, ThemeManager.IsDarkMode, useAcrylic: false, midnightOled: ThemeManager.IsMidnightOled);
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        string name = DisplayNameBox.Text.Trim();
        string start = StartCommandBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(start))
        {
            MessageBox.Show(this, "Display Name and Start Command are required.", "Missing Fields",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        Result = new ManagedScriptService
        {
            Id = string.IsNullOrWhiteSpace(_source.Id) ? $"script-{Guid.NewGuid():N}"[..15] : _source.Id,
            DisplayName = name,
            WorkingDirectory = string.IsNullOrWhiteSpace(WorkDirBox.Text) ? "~" : WorkDirBox.Text.Trim(),
            StartCommand = start,
            ScriptGlob = ScriptGlobBox.Text.Trim(),
            SelectedScript = _source.SelectedScript,
            ProcessName = ProcessNameBox.Text.Trim(),
            ProcessCommandMatch = CmdMatchBox.Text.Trim(),
            StopCommand = StopCmdBox.Text.Trim(),
            LocalHealthUrl = HealthUrlBox.Text.Trim(),
            LocalPropsUrl = PropsUrlBox.Text.Trim(),
            PinnedToHome = PinToHomeCheck.IsChecked == true
        };

        DialogResult = true;
        Close();
    }
}
