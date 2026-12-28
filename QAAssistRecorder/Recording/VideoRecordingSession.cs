using System.IO;
using ScreenRecorderLib;

namespace QAAssistRecorder.Recording;

internal sealed class VideoRecordingSession
{
    private readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource stopRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource finished = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Started => started.Task;
    public Task Completion { get; }
    public bool HasStarted => Started.IsCompletedSuccessfully;
    public bool IsStopping => stopRequested.Task.IsCompleted;
    public string PartialPath { get; }

    public VideoRecordingSession(RecordingSourceBase source, string folder, ScreenSize? outputSize,
        int bitrate, int frameRate, bool includeSystemAudio)
    {
        var options = new RecorderOptions
        {
            SourceOptions = new SourceOptions { RecordingSources = new List<RecordingSourceBase> { source } },
            OutputOptions = new OutputOptions
            {
                RecorderMode = RecorderMode.Video,
                OutputFrameSize = outputSize,
                Stretch = StretchMode.Uniform
            },
            VideoEncoderOptions = new VideoEncoderOptions
            {
                Framerate = frameRate,
                Bitrate = bitrate,
                IsFixedFramerate = true,
                IsHardwareEncodingEnabled = true,
                Encoder = new H264VideoEncoder { BitrateMode = H264BitrateControlMode.CBR, EncoderProfile = H264Profile.Main }
            },
            AudioOptions = new AudioOptions
            {
                IsAudioEnabled = includeSystemAudio,
                IsOutputDeviceEnabled = includeSystemAudio,
                IsInputDeviceEnabled = false
            },
            MouseOptions = new MouseOptions { IsMousePointerEnabled = true },
            SnapshotOptions = new SnapshotOptions { SnapshotsWithVideo = false },
            LogOptions = new LogOptions { IsLogEnabled = false }
        };

        string path = Path.Combine(folder, $"QA_{DateTime.Now:yyyyMMdd_HHmmss_fff}.mp4");
        PartialPath = path + ".partial";
        Completion = RecordAsync(options, path);
    }

    public void RequestStop() => stopRequested.TrySetResult();

    private async Task RecordAsync(RecorderOptions options, string path)
    {
        var timeout = TimeSpan.FromSeconds(30);
        var recording = Task.Run(() => RunRecorderAsync(options, path));
        try
        {
            await Task.WhenAny(Started, finished.Task, recording).WaitAsync(timeout).ConfigureAwait(false);
            await Task.WhenAny(stopRequested.Task, finished.Task, recording).ConfigureAwait(false);
            await recording.WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            RequestStop();
            finished.TrySetCanceled();
            throw new TimeoutException(HasStarted ? "녹화 종료 시간이 초과되었습니다." : "녹화 시작 시간이 초과되었습니다.");
        }

        File.Move(PartialPath, path);
    }

    private async Task RunRecorderAsync(RecorderOptions options, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var output = new FileStream(PartialPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
        try
        {
            using var stream = output;
            using var recorder = Recorder.CreateRecorder(options);
            recorder.OnStatusChanged += (_, e) =>
            {
                if (e.Status == RecorderStatus.Recording) started.TrySetResult();
            };
            recorder.OnRecordingComplete += (_, _) => finished.TrySetResult();
            recorder.OnRecordingFailed += (_, e) => finished.TrySetException(new InvalidOperationException(e.Error));

            if (IsStopping) throw new OperationCanceledException();
            recorder.Record(stream);
            if (await Task.WhenAny(stopRequested.Task, finished.Task) == stopRequested.Task)
                recorder.Stop();

            await finished.Task;
            if (!HasStarted) throw new InvalidOperationException("녹화가 시작되기 전에 종료되었습니다.");
        }
        catch
        {
            if (!HasStarted)
            {
                try
                {
                    File.Delete(PartialPath);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // 임시 파일 정리보다 녹화 실패 원인을 우선 전달합니다.
                }
            }
            throw;
        }
    }
}
