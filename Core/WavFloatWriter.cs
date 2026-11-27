namespace OpticalBeaconRx.Core;

/// <summary>Minimal mono IEEE-float WAV writer (sizes patched on close).</summary>
public sealed class WavFloatWriter : IDisposable
{
    readonly BinaryWriter _w;
    long _dataBytes;
    public string Path { get; }

    public WavFloatWriter(string path, int sampleRate)
    {
        Path = path;
        _w = new BinaryWriter(File.Create(path));
        _w.Write("RIFF"u8.ToArray()); _w.Write(0);
        _w.Write("WAVE"u8.ToArray());
        _w.Write("fmt "u8.ToArray()); _w.Write(16);
        _w.Write((short)3); _w.Write((short)1); _w.Write(sampleRate); _w.Write(sampleRate * 4);
        _w.Write((short)4); _w.Write((short)32);
        _w.Write("data"u8.ToArray()); _w.Write(0);
    }

    public void Write(float[] samples, int count)
    {
        for (int i = 0; i < count; i++) _w.Write(samples[i]);
        _dataBytes += count * 4L;
    }

    public void Dispose()
    {
        try
        {
            _w.Seek(4, SeekOrigin.Begin); _w.Write((int)(36 + _dataBytes));
            _w.Seek(40, SeekOrigin.Begin); _w.Write((int)_dataBytes);
        }
        finally { _w.Dispose(); }
    }
}
