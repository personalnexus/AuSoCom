using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using AuSoCom.Domain;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using PortAudioSharp;
using PortAudioStream = PortAudioSharp.Stream;

namespace AuSoCom.Audio;

public sealed class MacAudioEngine : IAudioEngine
{
    private const int SceneSampleRate = 44100;
    private static readonly WaveFormat SceneWaveFormat =
        WaveFormat.CreateIeeeFloatWaveFormat(SceneSampleRate, 2);

    private readonly object _gate = new();
    private readonly List<AudioOutputSession> _scenePlayers = [];
    private readonly List<IDisposable> _sceneResources = [];
    private Dictionary<Guid, SceneFadeEnvelope> _sceneFades = [];
    private long _sceneOperationId;
    private AudioOutputSession? _filePlayer;
    private MacMediaReader? _fileReader;
    private bool _disposed;

    public MacAudioEngine()
    {
        if (!OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("The macOS audio engine can only run on macOS.");

        PortAudio.Initialize();
    }

    public event Action<Exception>? PlaybackFailed;

    public IReadOnlyList<AudioDeviceDescriptor> GetInputDevices() => [];

    public IReadOnlyList<AudioDeviceDescriptor> GetOutputDevices()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var devices = new List<AudioDeviceDescriptor>();
            var duplicateNames = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var index = 0; index < PortAudio.DeviceCount; index++)
            {
                var info = PortAudio.GetDeviceInfo(index);
                if (info.maxOutputChannels < 2)
                    continue;

                var nameKey = $"{info.hostApi}:{info.name}";
                duplicateNames.TryGetValue(nameKey, out var duplicateIndex);
                duplicateNames[nameKey] = duplicateIndex + 1;
                var id = GetPersistentDeviceId(info.hostApi, info.name, duplicateIndex);
                devices.Add(new AudioDeviceDescriptor(
                    id,
                    info.name,
                    IsInput: false,
                    LegacyId: index.ToString(CultureInfo.InvariantCulture)));
            }

            return devices;
        }
    }

    public IReadOnlyList<string> GetAsioDrivers() => [];

    public TimeSpan GetFileDuration(MediaFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentException.ThrowIfNullOrWhiteSpace(file.Path);
        if (!File.Exists(file.Path))
            throw new FileNotFoundException("The selected media file does not exist.", file.Path);

        using var reader = new MacMediaReader(file.Path);
        return reader.TotalTime;
    }

    public void Play(MediaFile file, string? outputDeviceId = null)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentException.ThrowIfNullOrWhiteSpace(file.Path);
        if (!File.Exists(file.Path))
            throw new FileNotFoundException("The selected media file does not exist.", file.Path);

        lock (_gate)
        {
            ThrowIfDisposed();
            StopUnderLock();

            var reader = new MacMediaReader(file.Path);
            try
            {
                var start = file.StartTime ?? TimeSpan.Zero;
                if (start < TimeSpan.Zero || start > reader.TotalTime)
                    throw new InvalidOperationException("The file start time must be within the file duration.");
                if (file.EndTime is { } end && end <= start)
                    throw new InvalidOperationException("The file end time must be after its start time.");
                reader.CurrentTime = start;

                ISampleProvider source = GetStereoSource(reader.SampleProvider);
                if (file.EndTime is { } endTime)
                    source = new EndTimeSampleProvider(source, reader, endTime);
                source = new WdlResamplingSampleProvider(source, SceneSampleRate);

                _filePlayer = CreateOutputSession(source, outputDeviceId, stopOnEnd: true);
                _fileReader = reader;
            }
            catch
            {
                reader.Dispose();
                throw;
            }
        }
    }

    public TimeSpan? GetFilePlaybackPosition()
    {
        lock (_gate)
            return _fileReader?.CurrentTime;
    }

    public bool IsFilePlaybackPaused
    {
        get
        {
            lock (_gate)
                return _filePlayer?.IsPaused == true;
        }
    }

    public void PauseFilePlayback()
    {
        lock (_gate)
        {
            if (_filePlayer is not null)
                _filePlayer.IsPaused = true;
        }
    }

    public void ResumeFilePlayback()
    {
        lock (_gate)
        {
            if (_filePlayer is not null)
                _filePlayer.IsPaused = false;
        }
    }

    public void SeekFilePlayback(TimeSpan position)
    {
        lock (_gate)
        {
            if (_fileReader is null)
                return;

            _fileReader.CurrentTime = position < TimeSpan.Zero
                ? TimeSpan.Zero
                : position > _fileReader.TotalTime ? _fileReader.TotalTime : position;
        }
    }

    public void StopFilePlayback()
    {
        lock (_gate)
            StopFilePlaybackUnderLock();
    }

    public void StartScene(Scene scene, IReadOnlyList<MediaFile> files, IReadOnlyList<Device> devices)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(devices);

        lock (_gate)
        {
            ThrowIfDisposed();
            StopUnderLock();

            try
            {
                var sceneFiles = files.Where(file => scene.InputIds.Contains(file.Id)).ToArray();
                var unsupportedInputs = scene.InputIds
                    .Except(sceneFiles.Select(file => file.Id))
                    .ToArray();
                if (unsupportedInputs.Length > 0)
                    throw new PlatformNotSupportedException(
                        "This macOS version supports file inputs only; remove audio-device inputs from this scene.");

                var sceneOutputs = devices
                    .Where(device => scene.OutputIds.Contains(device.Id) &&
                                     device.Role is DeviceRole.OutputStereo or DeviceRole.OutputLeft or DeviceRole.OutputRight)
                    .ToArray();
                if (sceneOutputs.Length == 0)
                    throw new InvalidOperationException("The scene has no available output devices.");

                var fadeEnvelopes = scene.InputIds
                    .Distinct()
                    .ToDictionary(
                        inputId => inputId,
                        inputId => new SceneFadeEnvelope(
                            scene.GetInputDelay(inputId),
                            scene.GetInputFadeIn(inputId),
                            scene.GetInputFadeOut(inputId)));
                _sceneFades = fadeEnvelopes;

                var outputMixers = new Dictionary<string, MixingSampleProvider>(StringComparer.Ordinal);

                MixingSampleProvider GetOutputMixer(Device output)
                {
                    var deviceId = GetDeviceId(output);
                    if (!outputMixers.TryGetValue(deviceId, out var mixer))
                    {
                        mixer = new MixingSampleProvider(SceneWaveFormat) { ReadFully = true };
                        outputMixers.Add(deviceId, mixer);
                    }

                    return mixer;
                }

                foreach (var output in sceneOutputs)
                    GetOutputMixer(output);

                foreach (var mediaFile in sceneFiles)
                {
                    var fadeEnvelope = fadeEnvelopes[mediaFile.Id];
                    foreach (var output in sceneOutputs)
                    {
                        if (string.IsNullOrWhiteSpace(mediaFile.Path))
                            throw new ArgumentException($"The file path for '{mediaFile.ShortName}' is empty.");
                        if (!File.Exists(mediaFile.Path))
                            throw new FileNotFoundException("A scene media file does not exist.", mediaFile.Path);

                        var reader = new MacMediaReader(mediaFile.Path);
                        _sceneResources.Add(reader);
                        var start = mediaFile.StartTime ?? TimeSpan.Zero;
                        if (start < TimeSpan.Zero || start > reader.TotalTime)
                            throw new InvalidOperationException(
                                $"Start time must be within the file duration for '{mediaFile.ShortName}'.");
                        if (mediaFile.EndTime is { } endTime && endTime <= start)
                            throw new InvalidOperationException(
                                $"End time must be after start time for '{mediaFile.ShortName}'.");
                        reader.CurrentTime = start;

                        ISampleProvider source = GetStereoSource(reader.SampleProvider);
                        if (mediaFile.EndTime is { } limit)
                            source = new EndTimeSampleProvider(source, reader, limit);
                        source = new WdlResamplingSampleProvider(source, SceneSampleRate);
                        if (fadeEnvelope.Delay > TimeSpan.Zero)
                            source = new DelayedSampleProvider(source, fadeEnvelope, consumeSourceDuringDelay: false);
                        source = new RoutedSampleProvider(
                            source,
                            DeviceRole.InputStereo,
                            output.Role,
                            () => fadeEnvelope.Gain * GetRouteGain(scene, mediaFile.Id, output.Id));
                        GetOutputMixer(output).AddMixerInput(source);
                    }
                }

                foreach (var (deviceId, mixer) in outputMixers)
                {
                    var player = CreateOutputSession(
                        mixer,
                        deviceId,
                        stopOnEnd: false);
                    _scenePlayers.Add(player);
                }
            }
            catch (Exception playbackException)
            {
                try
                {
                    StopUnderLock();
                }
                catch (Exception cleanupException)
                {
                    throw new AggregateException(
                        "Scene playback setup failed and its audio resources could not all be released.",
                        playbackException,
                        cleanupException);
                }

                throw;
            }
        }
    }

    public async Task StopAsync()
    {
        Dictionary<Guid, SceneFadeEnvelope> fadeEnvelopes;
        long operationId;
        var duration = TimeSpan.Zero;

        lock (_gate)
        {
            fadeEnvelopes = _sceneFades;
            if (fadeEnvelopes.Count == 0)
            {
                StopUnderLock();
                return;
            }

            foreach (var fadeEnvelope in fadeEnvelopes.Values)
            {
                var inputFadeOut = fadeEnvelope.BeginFadeOut();
                if (inputFadeOut > duration)
                    duration = inputFadeOut;
            }

            operationId = ++_sceneOperationId;
        }

        if (duration > TimeSpan.Zero)
            await DelayFor(duration).ConfigureAwait(false);

        lock (_gate)
        {
            if (_sceneOperationId == operationId && ReferenceEquals(_sceneFades, fadeEnvelopes))
                StopUnderLock();
        }
    }

    public void Stop()
    {
        lock (_gate)
            StopUnderLock();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            try
            {
                StopUnderLock();
            }
            finally
            {
                _disposed = true;
                PortAudio.Terminate();
            }
        }
    }

    internal static float GetRouteGain(Scene scene, Guid inputId, Guid outputId)
    {
        if (scene.IsInputMuted(inputId) || scene.IsOutputMuted(outputId))
            return 0;

        var gainDb = scene.GetInputGainDb(inputId) + scene.GetOutputGainDb(outputId);
        return (float)(
            scene.GetRouting(inputId, outputId) / 100 *
            scene.GetInputVolume(inputId) / 100 *
            scene.GetOutputVolume(outputId) / 100 *
            Math.Pow(10, gainDb / 20));
    }

    private AudioOutputSession CreateOutputSession(
        ISampleProvider source,
        string? outputDeviceId,
        bool stopOnEnd)
    {
        var deviceIndex = ResolveOutputDeviceIndex(outputDeviceId);
        return new AudioOutputSession(
            source,
            deviceIndex,
            stopOnEnd,
            exception => PlaybackFailed?.Invoke(exception));
    }

    private static int ResolveOutputDeviceIndex(string? deviceId)
    {
        var deviceIndex = string.IsNullOrWhiteSpace(deviceId)
            ? PortAudio.DefaultOutputDevice
            : ResolveEnumeratedOutputIndex(deviceId);

        if (deviceIndex < 0 || deviceIndex >= PortAudio.DeviceCount)
            throw new InvalidOperationException("The selected macOS output device is no longer available.");

        var device = PortAudio.GetDeviceInfo(deviceIndex);
        if (device.maxOutputChannels < 2)
            throw new InvalidOperationException($"The output device '{device.name}' does not support stereo playback.");

        return deviceIndex;
    }

    private static int ResolveEnumeratedOutputIndex(string deviceId)
    {
        var duplicateNames = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < PortAudio.DeviceCount; index++)
        {
            var info = PortAudio.GetDeviceInfo(index);
            if (info.maxOutputChannels < 2)
                continue;

            var nameKey = $"{info.hostApi}:{info.name}";
            duplicateNames.TryGetValue(nameKey, out var duplicateIndex);
            duplicateNames[nameKey] = duplicateIndex + 1;
            if (string.Equals(
                    GetPersistentDeviceId(info.hostApi, info.name, duplicateIndex),
                    deviceId,
                    StringComparison.Ordinal))
                return index;
        }

        throw new InvalidOperationException("The selected macOS output device is no longer available.");
    }

    private static string GetPersistentDeviceId(int hostApi, string name, int duplicateOrdinal) =>
        $"mac:{hostApi}:{Convert.ToHexString(Encoding.UTF8.GetBytes(name))}:{duplicateOrdinal}";

    private static async Task DelayFor(TimeSpan duration)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < duration)
        {
            var remaining = duration - stopwatch.Elapsed;
            if (remaining <= TimeSpan.Zero)
                break;

            await Task.Delay(remaining > TimeSpan.FromDays(20) ? TimeSpan.FromDays(20) : remaining)
                .ConfigureAwait(false);
        }
    }

    private static string GetDeviceId(Device device) =>
        string.IsNullOrWhiteSpace(device.DeviceId) ? device.SystemName : device.DeviceId;

    private static ISampleProvider GetStereoSource(ISampleProvider source)
    {
        if (source.WaveFormat.Channels == 1)
            return new MonoToStereoSampleProvider(source);
        if (source.WaveFormat.Channels != 2)
            throw new NotSupportedException("Only mono and stereo audio files are supported on macOS.");

        return source;
    }

    private void StopFilePlaybackUnderLock()
    {
        var player = _filePlayer;
        _filePlayer = null;
        var reader = _fileReader;
        _fileReader = null;

        try
        {
            player?.Dispose();
        }
        finally
        {
            reader?.Dispose();
        }
    }

    private void StopUnderLock()
    {
        _sceneOperationId++;
        _sceneFades = [];
        List<Exception>? disposalErrors = null;

        foreach (var player in _scenePlayers)
            DisposeResource(player);
        _scenePlayers.Clear();

        foreach (var resource in _sceneResources.AsEnumerable().Reverse())
            DisposeResource(resource);
        _sceneResources.Clear();

        try
        {
            StopFilePlaybackUnderLock();
        }
        catch (Exception exception)
        {
            (disposalErrors ??= []).Add(exception);
        }

        if (disposalErrors is { Count: 1 })
            throw disposalErrors[0];
        if (disposalErrors is { Count: > 1 })
            throw new AggregateException("One or more macOS audio resources could not be released.", disposalErrors);

        void DisposeResource(IDisposable resource)
        {
            try
            {
                resource.Dispose();
            }
            catch (Exception exception)
            {
                (disposalErrors ??= []).Add(exception);
            }
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private sealed class AudioOutputSession : IDisposable
    {
        private readonly ISampleProvider _source;
        private readonly bool _stopOnEnd;
        private readonly Action<Exception> _onFailure;
        private readonly PortAudioStream _stream;
        private float[] _buffer = [];
        private int _isPaused;

        public AudioOutputSession(
            ISampleProvider source,
            int deviceIndex,
            bool stopOnEnd,
            Action<Exception> onFailure)
        {
            _source = source;
            _stopOnEnd = stopOnEnd;
            _onFailure = onFailure;

            var device = PortAudio.GetDeviceInfo(deviceIndex);
            var parameters = new StreamParameters
            {
                device = deviceIndex,
                channelCount = 2,
                sampleFormat = SampleFormat.Float32,
                suggestedLatency = device.defaultHighOutputLatency,
                hostApiSpecificStreamInfo = IntPtr.Zero
            };

            _stream = new PortAudioStream(
                null,
                parameters,
                SceneSampleRate,
                PortAudio.FramesPerBufferUnspecified,
                StreamFlags.NoFlag,
                Render,
                this);

            try
            {
                _stream.Start();
            }
            catch
            {
                _stream.Dispose();
                throw;
            }
        }

        public bool IsPaused
        {
            get => Volatile.Read(ref _isPaused) != 0;
            set => Volatile.Write(ref _isPaused, value ? 1 : 0);
        }

        public void Dispose() => _stream.Dispose();

        private static StreamCallbackResult Render(
            IntPtr input,
            IntPtr output,
            uint frameCount,
            ref StreamCallbackTimeInfo timeInfo,
            StreamCallbackFlags statusFlags,
            IntPtr userData)
        {
            var session = GCHandle.FromIntPtr(userData).Target as AudioOutputSession;
            if (session is null || output == IntPtr.Zero)
                return StreamCallbackResult.Abort;

            try
            {
                var sampleCount = checked((int)frameCount * 2);
                if (session._buffer.Length < sampleCount)
                    Array.Resize(ref session._buffer, sampleCount);

                var isPaused = session.IsPaused;
                var samplesRead = isPaused ? sampleCount : session._source.Read(session._buffer, 0, sampleCount);
                if (isPaused)
                    Array.Clear(session._buffer, 0, sampleCount);
                else if (samplesRead < sampleCount)
                    Array.Clear(session._buffer, samplesRead, sampleCount - samplesRead);
                Marshal.Copy(session._buffer, 0, output, sampleCount);

                return session._stopOnEnd && !isPaused && samplesRead < sampleCount
                    ? StreamCallbackResult.Complete
                    : StreamCallbackResult.Continue;
            }
            catch (Exception exception)
            {
                if (session._buffer.Length > 0)
                {
                    Array.Clear(session._buffer);
                    Marshal.Copy(session._buffer, 0, output, session._buffer.Length);
                }

                session._onFailure(exception);
                return StreamCallbackResult.Abort;
            }
        }
    }

    private sealed class EndTimeSampleProvider(
        ISampleProvider source,
        MacMediaReader reader,
        TimeSpan endTime) : ISampleProvider
    {
        public WaveFormat WaveFormat => source.WaveFormat;

        public int Read(float[] buffer, int offset, int count)
        {
            var remaining = endTime - reader.CurrentTime;
            if (remaining <= TimeSpan.Zero)
                return 0;

            var remainingFrames = (long)Math.Floor(remaining.TotalSeconds * WaveFormat.SampleRate);
            var remainingSamples = remainingFrames * WaveFormat.Channels;
            if (remainingSamples <= 0)
                return 0;

            return source.Read(buffer, offset, (int)Math.Min(count, remainingSamples));
        }
    }

    private sealed class RoutedSampleProvider(
        ISampleProvider source,
        DeviceRole inputRole,
        DeviceRole outputRole,
        Func<float> getGain) : ISampleProvider
    {
        private float[] _sourceBuffer = [];

        public WaveFormat WaveFormat => SceneWaveFormat;

        public int Read(float[] buffer, int offset, int count)
        {
            var requestedFrames = count / 2;
            var sourceChannels = source.WaveFormat.Channels;
            var sourceSamplesNeeded = requestedFrames * sourceChannels;
            if (_sourceBuffer.Length < sourceSamplesNeeded)
                Array.Resize(ref _sourceBuffer, sourceSamplesNeeded);
            var samplesRead = source.Read(_sourceBuffer, 0, sourceSamplesNeeded);
            var framesRead = samplesRead / sourceChannels;
            var gain = getGain();

            for (var frame = 0; frame < framesRead; frame++)
            {
                var sampleIndex = frame * sourceChannels;
                var left = _sourceBuffer[sampleIndex];
                var right = sourceChannels > 1 ? _sourceBuffer[sampleIndex + 1] : left;

                if (inputRole == DeviceRole.InputLeft)
                    right = left;
                else if (inputRole == DeviceRole.InputRight)
                    left = right;

                var outputIndex = offset + frame * 2;
                if (outputRole == DeviceRole.OutputLeft)
                {
                    buffer[outputIndex] = (left + right) * 0.5f * gain;
                    buffer[outputIndex + 1] = 0;
                }
                else if (outputRole == DeviceRole.OutputRight)
                {
                    buffer[outputIndex] = 0;
                    buffer[outputIndex + 1] = (left + right) * 0.5f * gain;
                }
                else
                {
                    buffer[outputIndex] = left * gain;
                    buffer[outputIndex + 1] = right * gain;
                }
            }

            return framesRead * 2;
        }
    }
}
