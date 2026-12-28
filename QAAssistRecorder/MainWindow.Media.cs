using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Windows.Storage;
using Windows.Storage.FileProperties;

namespace QAAssistRecorder;

public partial class MainWindow
{
    private enum MediaKind { Unknown, Video, Image }

    private readonly SemaphoreSlim thumbnailSlots = new(4);
    private CancellationTokenSource? mediaRequests;
    private string saveFolder = "";

    private void CancelMediaRequests()
    {
        if (mediaRequests == null) return;
        mediaRequests.Cancel();
        mediaRequests.Dispose();
        mediaRequests = null;
        MediaGrid.ItemsSource = null;
    }

    private void SetSaveFolder(string path)
    {
        saveFolder = path;
        OpenFolderButton.IsEnabled = true;
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify);
        SaveFolderPath.Text = profile.Length > 0 && path.StartsWith(profile, StringComparison.OrdinalIgnoreCase)
            && (path.Length == profile.Length || path[profile.Length] == Path.DirectorySeparatorChar)
            ? Path.Combine(Path.GetDirectoryName(profile)!, "{User}") + path[profile.Length..]
            : path;
    }

    private void SelectSaveFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "저장 폴더 선택",
            InitialDirectory = saveFolder,
            Multiselect = false
        };

        if (dialog.ShowDialog(this) != true ||
            string.Equals(saveFolder, dialog.FolderName, StringComparison.OrdinalIgnoreCase)) return;

        ConfirmDiscardEdits(() =>
        {
            SetSaveFolder(dialog.FolderName);
            if (!SaveSettings())
                ShowAppDialog("설정 저장", "설정을 저장하지 못했습니다.", warning: true);
            if (EditMenu.IsChecked == true) RefreshMedia();
            UpdateCaptureButtons();
        });
    }

    private void OpenSaveFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(saveFolder) { UseShellExecute = true });
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            ShowAppDialog("저장 폴더", $"저장 폴더를 열 수 없습니다.\n{error.Message}", warning: true);
        }
    }

    private async void RefreshMedia(string? selectPath = null)
    {
        CancelMediaRequests();
        mediaRequests = new CancellationTokenSource();
        var token = mediaRequests.Token;
        string folder = saveFolder;
        if (string.IsNullOrEmpty(folder))
        {
            MediaStatus.Text = "저장 폴더를 선택하세요.";
            return;
        }
        MediaStatus.Text = "불러오는 중…";
        try
        {
            var files = await Task.Run(() => Directory.Exists(folder)
                ? new DirectoryInfo(folder).EnumerateFiles()
                    .TakeWhile(_ => !token.IsCancellationRequested)
                    .Where(file => MediaType(file) != MediaKind.Unknown)
                    .OrderByDescending(file => file.LastWriteTimeUtc).ToArray()
                : Array.Empty<FileInfo>());
            if (token.IsCancellationRequested) return;

            MediaGrid.ItemsSource = files;
            ApplyMediaFilter();
            if (selectPath != null)
                MediaGrid.SelectedItem = files.FirstOrDefault(file => file.FullName == selectPath);
        }
        catch (DirectoryNotFoundException)
        {
            if (!token.IsCancellationRequested) MediaStatus.Text = "표시할 파일이 없습니다.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (!token.IsCancellationRequested) MediaStatus.Text = "폴더를 읽을 수 없습니다.";
        }
    }

    private static MediaKind MediaType(FileInfo file) => file.Extension.ToLowerInvariant() switch
    {
        ".mp4" => MediaKind.Video,
        ".png" => MediaKind.Image,
        _ => MediaKind.Unknown
    };

    private void MediaFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (restoringSelection || MediaGrid?.ItemsSource == null) return;
        if (VideoFilter.IsSelected && HasEdits)
        {
            ConfirmSelectionChange(MediaFilter, e);
            return;
        }
        ApplyMediaFilter();
    }

    private void ConfirmSelectionChange(ListBox list, SelectionChangedEventArgs e)
    {
        var nextItem = list.SelectedItem;
        restoringSelection = true;
        try
        {
            list.SelectedItem = e.RemovedItems.Count > 0 ? e.RemovedItems[0] : null;
        }
        finally
        {
            restoringSelection = false;
        }
        ConfirmDiscardEdits(() => list.SelectedItem = nextItem);
    }

    private void ApplyMediaFilter()
    {
        var type = VideoFilter.IsSelected ? MediaKind.Video : MediaKind.Image;
        MediaGrid.Items.Filter = AllFilter.IsSelected ? null : item => MediaType((FileInfo)item) == type;
        MediaStatus.Text = MediaGrid.HasItems ? "" : "표시할 파일이 없습니다.";
    }

    private async void MediaGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (restoringSelection) return;
        if (HasEdits)
        {
            ConfirmSelectionChange(MediaGrid, e);
            return;
        }
        ClearEdits();
        PhotoSurface.Visibility = Visibility.Collapsed;
        EditorImage.Source = null;
        if (MediaGrid.SelectedItem is not FileInfo file)
        {
            EditorStatus.Text = "편집할 사진을 선택하세요";
            return;
        }

        if (MediaType(file) == MediaKind.Video)
        {
            EditorStatus.Text = "영상 편집은 아직 지원되지 않습니다";
            return;
        }

        EditorStatus.Text = "사진을 불러오는 중…";
        try
        {
            var photo = await Task.Run(() =>
            {
                using var stream = file.OpenRead();
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.StreamSource = stream;
                bitmap.EndInit();
                bitmap.Freeze();
                return bitmap;
            });
            if (MediaGrid.SelectedItem != file) return;
            double scale = 1000d / Math.Max(photo.PixelWidth, photo.PixelHeight);
            PhotoSurface.Width = photo.PixelWidth * scale;
            PhotoSurface.Height = photo.PixelHeight * scale;
            EditorImage.Source = photo;
            PhotoSurface.Visibility = Visibility.Visible;
            EditorStatus.Text = "";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException
                                      or ArgumentException or InvalidOperationException or COMException or FormatException)
        {
            if (MediaGrid.SelectedItem == file) EditorStatus.Text = "사진을 열 수 없습니다.";
        }
    }

    private static void SavePng(string path, BitmapSource bitmap, bool overwrite = false)
    {
        string folder = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(folder);
        string temporary = Path.Combine(folder, Path.GetRandomFileName());
        var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write);
        try
        {
            using (stream)
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                encoder.Save(stream);
            }
            File.Move(temporary, path, overwrite);
        }
        catch
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // 임시 파일 정리 실패보다 원래 저장 오류를 우선 전달합니다.
            }
            throw;
        }
    }

    private void UpdateMediaColumns(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        MediaGrid.Tag = e.NewValue == 0 ? 1 : 6 - (int)e.NewValue;
    }

    private async void MediaThumbnail_Loaded(object sender, RoutedEventArgs e)
    {
        var image = (Image)sender;
        if (mediaRequests == null || image.DataContext is not FileInfo file || image.Source != null) return;
        image.Tag = null;

        var token = mediaRequests.Token;
        try
        {
            await thumbnailSlots.WaitAsync(token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        try
        {
            if (token.IsCancellationRequested || !image.IsLoaded || image.DataContext != file) return;
            var source = await StorageFile.GetFileFromPathAsync(file.FullName);
            using var thumbnail = await source.GetThumbnailAsync(ThumbnailMode.SingleItem, 320);
            if (token.IsCancellationRequested || !image.IsLoaded || image.DataContext != file) return;
            if (thumbnail == null)
            {
                image.Tag = "Failed";
                return;
            }

            using var stream = thumbnail.AsStreamForRead();
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            image.Source = bitmap;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException
                                      or NotSupportedException or ArgumentException or InvalidOperationException or FormatException)
        {
            if (!token.IsCancellationRequested && image.DataContext == file) image.Tag = "Failed";
        }
        finally
        {
            thumbnailSlots.Release();
        }
    }
}
