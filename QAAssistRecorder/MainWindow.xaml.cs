using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace QAAssistRecorder;

public partial class MainWindow : Window
{
    private bool restoringSelection;
    private string numberBeforeEdit = "";
    private bool savingImage;
    private bool closePending;
    private Action? dialogAction;

    public MainWindow()
    {
        InitializeComponent();
        RestoreSettings();
        RefreshCaptureTargets(this, EventArgs.Empty);
    }

    private sealed record AppSettings(string? SaveFolder, string? ResolutionHeight,
        int Bitrate, int FrameRate, bool? IncludeSystemAudio);

    private static readonly string SettingsPath = Path.Combine(AppContext.BaseDirectory, "settings.json");

    private void RestoreSettings()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return;
            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath));
            if (settings == null) return;

            string? folder = settings.SaveFolder;
            ResolutionSelector.SelectedItem = ResolutionSelector.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(item => item.Tag as string == settings.ResolutionHeight) ?? OriginalResolutionOption;
            if (settings.Bitrate is >= 1 and <= MaximumBitrate)
                BitrateInput.Text = settings.Bitrate.ToString(CultureInfo.InvariantCulture);
            if (settings.FrameRate is >= 1 and <= MaximumFrameRate)
                FrameRateInput.Text = settings.FrameRate.ToString(CultureInfo.InvariantCulture);
            if (settings.IncludeSystemAudio is bool enabled) IncludeSystemAudio.IsChecked = enabled;

            if (!string.IsNullOrWhiteSpace(folder) && Path.IsPathFullyQualified(folder) && Directory.Exists(folder))
                SetSaveFolder(folder);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            // 설정을 읽지 못하면 화면의 기본값을 유지합니다.
        }
    }

    private bool SaveSettings()
    {
        if (BitrateInput.IsKeyboardFocused) RestoreInvalidNumber(BitrateInput);
        if (FrameRateInput.IsKeyboardFocused) RestoreInvalidNumber(FrameRateInput);
        if (!TryGetRecordingSettings(out int bitrate, out int frameRate)
            || ResolutionSelector.SelectedItem is not ComboBoxItem resolution) return false;

        var settings = new AppSettings(saveFolder, (string)resolution.Tag, bitrate, frameRate,
            IncludeSystemAudio.IsChecked == true);
        try
        {
            string temporary = SettingsPath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(settings));
            File.Move(temporary, SettingsPath, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void LoadInfo()
    {
        var assembly = typeof(MainWindow).Assembly;
        using var reader = new StreamReader(assembly.GetManifestResourceStream("Info.md")!);
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var block = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 14 };
            if (line.StartsWith("# ") || line.StartsWith("## "))
            {
                block.FontSize = line.StartsWith("# ") ? 24 : 18;
                block.FontWeight = FontWeights.SemiBold;
                line = line.TrimStart('#', ' ');
            }
            else if (line.StartsWith("- "))
                line = "•  " + line[2..];

            if (InfoContent.Children.Count > 0)
                block.Margin = new Thickness(0, block.FontSize > 14 ? 24 : 8, 0, 0);
            block.Text = line;
            InfoContent.Children.Add(block);
        }
    }

    private void SetImageSaving(bool saving)
    {
        savingImage = saving;
        MainMenu.IsEnabled = Workspace.IsEnabled = !saving;
        if (!saving && closePending && !AppDialog.IsVisible) Close();
    }

    private void ShowAppDialog(string title, string message, Action? confirm = null, bool warning = false)
    {
        dialogAction = confirm;
        DialogAccent.Background = (Brush)FindResource(warning ? "DialogWarningBrush"
            : confirm != null ? "DialogCautionBrush" : "PrimaryButtonBrush");
        DialogTitle.Text = title;
        DialogMessage.Text = message;
        DialogCancel.Visibility = confirm == null ? Visibility.Collapsed : Visibility.Visible;
        AppDialog.Visibility = Visibility.Visible;
        if (Mouse.Captured != null) Mouse.Capture(null);
        AppDialog.Focus();
    }

    private void AppDialog_Click(object sender, RoutedEventArgs e)
    {
        var action = dialogAction;
        dialogAction = null;
        AppDialog.Visibility = Visibility.Collapsed;
        if (sender == DialogConfirm) action?.Invoke();
        if (closePending && !savingImage && recordingSession == null) Close();
    }

    protected override void OnPreviewGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnPreviewGotKeyboardFocus(e);
        if (AppDialog?.IsVisible == true && e.NewFocus != AppDialog)
            e.Handled = true;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled) return;
        if (AppDialog.IsVisible)
        {
            e.Handled = true;
            if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
                AppDialog_Click(DialogCancel, e);
            return;
        }

        if (e.Key == Key.Tab)
        {
            e.Handled = true;
            return;
        }

        if (Keyboard.FocusedElement is TextBox || e.SystemKey == Key.F4) return;

        HandleEditorKey(e);
        e.Handled = true;
    }

    private void ConfirmDiscardEdits(Action? next = null)
    {
        if (!HasEdits)
        {
            next?.Invoke();
            return;
        }
        ShowAppDialog("편집 내용 삭제", "저장하지 않은 편집 내용이 모두 사라집니다.\n변경사항을 버리시겠습니까?", () =>
        {
            ClearEdits();
            next?.Invoke();
        });
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        const int DwmCaptionColor = 35;
        var color = ((SolidColorBrush)MainMenu.Background).Color;
        int captionColor = color.R | (color.G << 8) | (color.B << 16);
        DwmSetWindowAttribute(new WindowInteropHelper(this).Handle,
            DwmCaptionColor, ref captionColor, sizeof(int));
        UpdateCaptureSelection();
    }

    protected override void OnClosed(EventArgs e)
    {
        SaveSettings();
        CancelMediaRequests();
        ClearPreview();
        base.OnClosed(e);
    }

    private void Menu_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!HasEdits) return;
        e.Handled = true;
        ConfirmDiscardEdits(() => ((RadioButton)sender).IsChecked = true);
    }

    private void WorkspaceMenu_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || restoringSelection) return;

        if (sender == EditMenu)
        {
            ClearPreview();
            RefreshMedia();
            return;
        }
        if (HasEdits)
        {
            restoringSelection = true;
            try
            {
                EditMenu.IsChecked = true;
            }
            finally
            {
                restoringSelection = false;
            }
            ConfirmDiscardEdits(() => ((RadioButton)sender).IsChecked = true);
            return;
        }
        CancelMediaRequests();
        if (sender == InfoMenu)
        {
            ClearPreview();
            if (InfoContent.Children.Count == 0) LoadInfo();
            return;
        }
        string mode = ScreenshotMenu.IsChecked == true ? "캡처" : "녹화";
        CaptureOptionsTitle.Content = $"{mode} 대상";
        CaptureModeRow.Header = $"{mode} 설정";
        CaptureDisplayRow.Header = $"{mode} 화면";
        CaptureRegionRow.Header = $"{mode} 영역";
        UpdateCaptureSelection();
    }

    private void NumberInput_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        var input = (TextBox)sender;
        numberBeforeEdit = input.Text;
        input.CaretIndex = input.Text.Length;
    }

    private void NumberInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        var input = (TextBox)sender;
        if (input == StrokeInput || input == TextSizeInput) return;
        if (input == BitrateInput) UpdateBitrateDisplay(input, e);
        UpdateCaptureButtons();
    }

    private void NumberInput_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) =>
        RestoreInvalidNumber((TextBox)sender);

    private void RestoreInvalidNumber(TextBox input)
    {
        if (int.TryParse(input.Text, out int value) && value > 0) return;
        input.SetCurrentValue(TextBox.TextProperty, numberBeforeEdit);
    }

    private void NumberInput_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        e.Handled = !IsNumberInputValid((TextBox)sender, e.Text);
    }

    private void NumberInput_Pasting(object sender, DataObjectPastingEventArgs e)
    {
        if (e.DataObject.GetData(DataFormats.UnicodeText) is not string text
            || !IsNumberInputValid((TextBox)sender, text))
            e.CancelCommand();
    }

    private bool IsNumberInputValid(TextBox input, string insertedText)
    {
        string text = input.Text.Remove(input.SelectionStart, input.SelectionLength)
            .Insert(input.SelectionStart, insertedText);
        if (text.Any(c => !char.IsAsciiDigit(c))) return false;

        int maximum = input == StrokeInput ? (int)StrokeSize.Maximum
            : input == TextSizeInput ? (int)TextSize.Maximum
            : input == BitrateInput ? MaximumBitrate : MaximumFrameRate;
        return text.Length == 0
            || (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value) && value <= maximum);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel) return;
        if (savingImage)
        {
            e.Cancel = true;
            closePending = true;
            return;
        }
        if (AppDialog.IsVisible || HasEdits)
        {
            e.Cancel = true;
            if (!AppDialog.IsVisible) ConfirmDiscardEdits(Close);
            return;
        }
        if (recordingSession != null)
        {
            e.Cancel = true;
            closePending = true;
            if (recordingSession.HasStarted) StopRecording();
        }
    }
}
