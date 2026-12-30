using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using QAAssistRecorder.Interop;
using QAAssistRecorder.Recording;
using QAAssistRecorder.Views;
using ScreenRecorderLib;

namespace QAAssistRecorder;

public partial class MainWindow
{
    private const int MaximumBitrate = 999_999_999;
    private const int MaximumFrameRate = 999;

    private bool updatingTargets;
    private (CaptureDisplay Display, ScreenRect Bounds)? selectedRegion;
    private (int Width, int Height) displayedSize;
    private CapturePreview? capturePreview;
    private PreviewSource? previewSource;
    private VideoRecordingSession? recordingSession;

    private sealed record PreviewSource(IntPtr Handle, bool IsWindow, Int32Rect? Crop = null);

    private bool CanCapture => capturePreview != null
        && !string.IsNullOrWhiteSpace(saveFolder);

    private bool TryGetRecordingSettings(out int bitrate, out int frameRate)
    {
        bool validBitrate = int.TryParse(BitrateInput.Text, NumberStyles.None, CultureInfo.InvariantCulture, out bitrate);
        bool validFrameRate = int.TryParse(FrameRateInput.Text, NumberStyles.None, CultureInfo.InvariantCulture, out frameRate);
        return validBitrate && bitrate is >= 1 and <= MaximumBitrate
            && validFrameRate && frameRate is >= 1 and <= MaximumFrameRate;
    }

    private void UpdateCaptureButtons()
    {
        if (ScreenshotButton == null || RecordButton == null) return;

        ScreenshotButton.IsEnabled = RecordingOptions.IsEnabled && CanCapture && PreviewImage.Source != null;
        bool isRecording = recordingSession?.HasStarted == true;
        RecordButton.IsEnabled = recordingSession == null
            ? RecordingOptions.IsEnabled && CanCapture && ResolutionSelector.SelectedItem != null
                && TryGetRecordingSettings(out _, out _)
            : isRecording && !recordingSession.IsStopping;
        RecordButton.Content = recordingSession switch
        {
            null => "녹화 시작",
            { IsStopping: true } => "녹화 저장 중",
            { HasStarted: true } => "녹화 종료",
            _ => "녹화 준비 중"
        };
        RecordButton.Style = (Style)FindResource(isRecording ? "RecordingButtonStyle" : "FlatButtonStyle");
    }

    private void WindowMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized) return;

        updatingTargets = true;
        TargetWindowSelector.SelectedIndex = -1;
        TargetDisplaySelector.SelectedIndex = -1;
        selectedRegion = null;
        SelectedRegionText.Text = "영역 선택";
        updatingTargets = false;

        RefreshCaptureTargets(this, EventArgs.Empty);
    }

    private void CaptureTarget_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized || updatingTargets) return;
        UpdateCaptureSelection();
    }

    private void RefreshCaptureTargets(object? sender, EventArgs e)
    {
        if (RegionWindowMode.IsSelected)
        {
            UpdateCaptureSelection();
            return;
        }

        bool isWindow = SpecificWindowMode.IsSelected;
        var selector = isWindow ? TargetWindowSelector : TargetDisplaySelector;
        var previous = selector.SelectedItem;
        updatingTargets = true;
        try
        {
            IReadOnlyList<object> targets = isWindow
                ? CaptureTargets.GetWindows()
                : CaptureTargets.GetDisplays();
            selector.ItemsSource = targets;
            if (previous is CaptureWindow window)
                selector.SelectedItem = targets.OfType<CaptureWindow>().FirstOrDefault(item => item.Handle == window.Handle);
            else if (previous is CaptureDisplay display)
                selector.SelectedItem = targets.OfType<CaptureDisplay>().FirstOrDefault(item => item.DeviceName == display.DeviceName);

            if (!isWindow && selector.SelectedIndex < 0 && targets.Count > 0)
            {
                selector.SelectedIndex = 0;
            }
            selector.Tag = targets.Count == 0
                ? (isWindow ? "선택할 수 있는 창이 없습니다" : "선택할 화면이 없습니다")
                : (isWindow ? "창 선택" : "화면 선택");
        }
        catch (Win32Exception)
        {
            selector.ItemsSource = null;
            selector.Tag = isWindow ? "창 목록을 불러오지 못했습니다" : "화면 목록을 불러오지 못했습니다";
        }
        finally
        {
            updatingTargets = false;
        }

        UpdateCaptureSelection();
    }

    private void SelectRegion_Click(object sender, RoutedEventArgs e)
    {
        ClearPreview();
        try
        {
            if (RegionSelectionWindow.SelectRegion(this) is { } region)
            {
                selectedRegion = region;
                var bounds = region.Bounds;
                SelectedRegionText.Text = $"X {bounds.Left:0}, Y {bounds.Top:0} · {bounds.Width:0} × {bounds.Height:0}";
            }
        }
        catch (Win32Exception)
        {
            ShowAppDialog("영역 선택", "화면 목록을 불러오지 못했습니다.", warning: true);
        }
        finally
        {
            UpdateCaptureSelection();
        }
    }

    private void UpdateCaptureSelection()
    {
        if (PresentationSource.FromVisual(this) == null || EditMenu.IsChecked == true || InfoMenu.IsChecked == true) return;

        PreviewSource? source = null;
        string placeholder;
        if (SpecificWindowMode.IsSelected)
        {
            placeholder = "대상 윈도우를 선택해 주세요.";
            if (TargetWindowSelector.SelectedItem is CaptureWindow window)
            {
                source = new PreviewSource(window.Handle, true);
            }
        }
        else if (RegionWindowMode.IsSelected)
        {
            placeholder = "대상 영역을 선택해 주세요.";
            if (selectedRegion is { } region)
            {
                var bounds = region.Bounds;
                var crop = new Int32Rect((int)bounds.Left, (int)bounds.Top, (int)bounds.Width, (int)bounds.Height);
                source = new PreviewSource(region.Display.Handle, false, crop);
            }
        }
        else
        {
            placeholder = "대상 화면을 선택해 주세요.";
            if (TargetDisplaySelector.SelectedItem is CaptureDisplay display)
            {
                source = new PreviewSource(display.Handle, false);
            }
        }

        if (source != null && source == previewSource) return;
        ClearPreview();
        PreviewStatus.Text = source == null ? placeholder : "미리보기를 준비하고 있습니다.";
        if (source == null)
        {
            UpdateCaptureButtons();
            return;
        }

        try
        {
            capturePreview = new CapturePreview(source.Handle, source.IsWindow, source.Crop);
            previewSource = source;
            CompositionTarget.Rendering += UpdatePreviewFrame;
            UpdateOriginalResolution(capturePreview.SourceSize);
            UpdateCaptureButtons();
        }
        catch (Exception error) when (IsPreviewError(error))
        {
            ShowPreviewError(error);
        }
    }

    private void UpdateOriginalResolution((int Width, int Height) source)
    {
        displayedSize = source;
        OriginalResolutionOption.Content = source == default
            ? "원본 해상도"
            : $"원본 해상도 ({source.Width} × {source.Height})";
    }

    private void UpdatePreviewFrame(object? sender, EventArgs e)
    {
        if (capturePreview == null) return;
        var sourceSize = capturePreview.SourceSize;
        if (sourceSize != displayedSize && recordingSession == null) UpdateOriginalResolution(sourceSize);
        if (!PreviewHost.IsVisible || PreviewHost.ActualWidth <= 0 || PreviewHost.ActualHeight <= 0) return;
        try
        {
            var dpi = VisualTreeHelper.GetDpi(PreviewHost);
            int width = Math.Max(1, (int)Math.Ceiling(PreviewHost.ActualWidth * dpi.DpiScaleX));
            int height = Math.Max(1, (int)Math.Ceiling(PreviewHost.ActualHeight * dpi.DpiScaleY));
            var frame = capturePreview.CaptureFrame(width, height);
            if (!ReferenceEquals(PreviewImage.Source, frame))
            {
                PreviewImage.Source = frame;
                UpdateCaptureButtons();
            }
        }
        catch (Exception error) when (IsPreviewError(error))
        {
            ShowPreviewError(error);
        }
    }

    private static bool IsPreviewError(Exception error) => error is ExternalException or SharpDX.SharpDXException
        or InvalidOperationException or ArgumentException or UnauthorizedAccessException;

    private void ShowPreviewError(Exception error)
    {
        ClearPreview();
        UpdateCaptureButtons();
        PreviewStatus.Text = $"미리보기를 표시할 수 없습니다.\n{error.Message}";
    }

    private void ClearPreview()
    {
        CompositionTarget.Rendering -= UpdatePreviewFrame;
        capturePreview?.Dispose();
        capturePreview = null;
        previewSource = null;
        PreviewImage.Source = null;
        if (displayedSize != default) UpdateOriginalResolution(default);
    }

    private async void ScreenshotButton_Click(object sender, RoutedEventArgs e)
    {
        if (!RecordingOptions.IsEnabled || !CanCapture || previewSource is not { } source) return;

        RecordingOptions.IsEnabled = false;
        SetImageSaving(true);
        ScreenshotButton.Content = "캡처 중…";
        UpdateCaptureButtons();
        try
        {
            var snapshot = await CapturePreview.TakeSnapshotAsync(source.Handle, source.IsWindow, source.Crop);
            string path = Path.Combine(saveFolder, $"Screenshot_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png");
            await Task.Run(() => SavePng(path, snapshot));
            ShowAppDialog("캡처 완료", "캡처 이미지가 저장되었습니다.");
        }
        catch (Exception error) when (IsPreviewError(error) || error is IOException or NotSupportedException)
        {
            ShowAppDialog("캡처 실패", $"캡처 이미지를 저장할 수 없습니다.\n{error.Message}", warning: true);
        }
        finally
        {
            RecordingOptions.IsEnabled = true;
            SetImageSaving(false);
            ScreenshotButton.Content = "캡처";
            UpdateCaptureButtons();
        }
    }

    private async void RecordButton_Click(object sender, RoutedEventArgs e)
    {
        if (recordingSession != null)
        {
            StopRecording();
            return;
        }

        if (!CanCapture || ResolutionSelector.SelectedItem is not ComboBoxItem resolution
            || !TryGetRecordingSettings(out int bitrate, out int frameRate))
        {
            UpdateCaptureButtons();
            return;
        }

        try
        {
            int height = int.Parse((string)resolution.Tag, CultureInfo.InvariantCulture);
            // 16:9 프리셋의 너비를 가장 가까운 짝수로 맞춥니다.
            int width = (int)Math.Round(height * 16d / 9 / 2) * 2;
            var outputSize = resolution == OriginalResolutionOption ? null : new ScreenSize(width, height);
            var session = new VideoRecordingSession(SelectRecordingSource(), saveFolder,
                outputSize, bitrate, frameRate, IncludeSystemAudio.IsChecked == true);
            recordingSession = session;
            RecordingOptions.IsEnabled = false;
            UpdateCaptureButtons();

            await Task.WhenAny(session.Started, session.Completion);
            if (!session.Completion.IsCompleted)
            {
                if (closePending) StopRecording();
                else UpdateCaptureButtons();
            }

            await session.Completion;
            ShowAppDialog("녹화 완료", "녹화 영상이 저장되었습니다.");
        }
        catch (Exception error)
        {
            string message = error.Message;
            if (recordingSession is { HasStarted: true } session && File.Exists(session.PartialPath))
                message += $"\n완료되지 않은 파일이 남아 있습니다.\n{session.PartialPath}";
            ShowAppDialog("녹화 실패", message, warning: true);
        }
        finally
        {
            recordingSession = null;
            RecordingOptions.IsEnabled = true;
            UpdateCaptureButtons();
        }
    }

    private RecordingSourceBase SelectRecordingSource()
    {
        if (SpecificWindowMode.IsSelected)
        {
            if (TargetWindowSelector.SelectedItem is not CaptureWindow target)
            {
                throw new InvalidOperationException("타겟 윈도우를 선택해 주세요.");
            }

            return new WindowRecordingSource(target.Handle);
        }

        if (RegionWindowMode.IsSelected)
        {
            if (selectedRegion is not { } region)
            {
                throw new InvalidOperationException("녹화 영역을 먼저 선택해 주세요.");
            }

            var regionSource = new DisplayRecordingSource(region.Display.DeviceName);
            regionSource.SourceRect = region.Bounds;
            return regionSource;
        }

        if (TargetDisplaySelector.SelectedItem is not CaptureDisplay display)
        {
            throw new InvalidOperationException("녹화할 화면을 선택해 주세요.");
        }

        return new DisplayRecordingSource(display.DeviceName);
    }

    private void UpdateBitrateDisplay(object sender, RoutedEventArgs e)
    {
        if (BitrateConvertedText == null) return;

        var input = (TextBox)sender;
        if (!int.TryParse(input.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int bitrate) || bitrate <= 0)
        {
            BitrateConvertedText.Text = string.Empty;
            return;
        }

        (decimal divisor, string unit) = bitrate switch
        {
            >= 1_000_000 => (1_000_000m, "Mbps"),
            >= 1_000 => (1_000m, "kbps"),
            _ => (1m, "bps")
        };
        decimal roundedBitrate = Math.Round(bitrate / divisor, MidpointRounding.AwayFromZero);
        BitrateConvertedText.Text = string.Create(CultureInfo.InvariantCulture, $"{roundedBitrate:0} {unit}");
    }

    private void StopRecording()
    {
        recordingSession?.RequestStop();
        UpdateCaptureButtons();
    }
}
