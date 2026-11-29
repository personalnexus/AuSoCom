using NAudio.Wave;
using NLayer.NAudioSupport;

namespace AuSoCom.Audio;

internal sealed class MacMediaReader : IDisposable
{
    private readonly WaveStream _stream;
    private readonly ISampleProvider _sampleProvider;

    public MacMediaReader(string path)
    {
        if (string.Equals(Path.GetExtension(path), ".mp3", StringComparison.OrdinalIgnoreCase))
        {
            var decompressorBuilder = new Mp3FileReader.FrameDecompressorBuilder(
                waveFormat => new Mp3FrameDecompressor(waveFormat));
            _stream = new Mp3FileReaderBase(path, decompressorBuilder);
            _sampleProvider = _stream.ToSampleProvider();
        }
        else
        {
            var reader = new AudioFileReader(path);
            _stream = reader;
            _sampleProvider = reader;
        }
    }

    public ISampleProvider SampleProvider => _sampleProvider;

    public TimeSpan TotalTime => _stream.TotalTime;

    public TimeSpan CurrentTime
    {
        get => _stream.CurrentTime;
        set => _stream.CurrentTime = value;
    }

    public void Dispose() => _stream.Dispose();
}
