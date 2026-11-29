namespace AuSoCom.Audio;

public static class AudioEngineFactory
{
    public static IAudioEngine Create() =>
        OperatingSystem.IsMacOS() ? new MacAudioEngine() : new NAudioEngine();
}
