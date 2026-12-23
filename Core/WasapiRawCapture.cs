using System.Runtime.InteropServices;

namespace OpticalBeaconRx.Core;

/// <summary>
/// WASAPI shared-mode capture that asks Windows for a RAW stream (AUDCLNT_STREAMOPTIONS_RAW), so the
/// device's "audio enhancements" / effects (APOs: AGC, noise suppression, EQ...) are bypassed for this
/// application only. Windows' own settings are not changed. Delivers channels 0 and 1 as floats.
/// </summary>
public sealed class WasapiRawCapture : IDisposable
{
    public record DeviceInfo(string Id, string Name);

    /// <summary>
    /// The one device enumerator for the whole program, created once and never disposed.
    /// Windows hands every caller in a process the same enumerator object, and .NET wraps it once, as the
    /// class of whoever created it first; a second, different class then can't be cast to it, and NAudio's
    /// Dispose would release it for everyone. So: NAudio's wrapper, made first, shared by the device list,
    /// change notifications and (via an interface cast) the capture code.
    /// </summary>
    public static readonly NAudio.CoreAudioApi.MMDeviceEnumerator Enumerator = new();

    /// <summary>Active capture endpoints (WASAPI friendly names, not truncated like WinMM ones).</summary>
    public static List<DeviceInfo> Devices()
    {
        var list = new List<DeviceInfo>();
        foreach (var d in Enumerator.EnumerateAudioEndPoints(NAudio.CoreAudioApi.DataFlow.Capture, NAudio.CoreAudioApi.DeviceState.Active))
            list.Add(new DeviceInfo(d.ID, d.FriendlyName));
        return list;
    }

    /// <summary>The shared enumerator as our own COM interface (interface casts work on any wrapper).</summary>
    static IMMDeviceEnumerator ComEnumerator()
    {
        _ = Enumerator;   // make sure NAudio's wrapper exists first
        return (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(MMDeviceEnumeratorClsid));
    }

    /// <summary>A device's format as this class opens it (shared mode, RAW stream: the true channel count;
    /// without RAW Windows shows a mono input as two identical channels), which is the only rate it can
    /// capture at since Windows resampling is refused; and the other rates the driver supports, usable
    /// after changing the device's default format in Windows Sound settings.</summary>
    public record FormatInfo(int Rate, int Channels, List<int> OtherRates);

    public static FormatInfo GetFormat(string deviceId)
    {
        ComEnumerator().GetDevice(deviceId, out var dev);
        var iid = typeof(IAudioClient2).GUID;
        dev.Activate(ref iid, 0x17, IntPtr.Zero, out object o);
        var client = (IAudioClient2)o;
        try
        {
            var props = new AudioClientProperties { cbSize = (uint)Marshal.SizeOf<AudioClientProperties>(), Options = 1 /* RAW */ };
            try { client.SetClientProperties(ref props); } catch { }
            client.GetMixFormat(out IntPtr pf);
            int rate, ch;
            try { ch = (ushort)Marshal.ReadInt16(pf, 2); rate = Marshal.ReadInt32(pf, 4); }
            finally { Marshal.FreeCoTaskMem(pf); }

            var other = new List<int>();
            IntPtr wf = Marshal.AllocCoTaskMem(18);
            try
            {
                foreach (int r in new[] { 44100, 48000, 88200, 96000, 176400, 192000 })
                {
                    if (r == rate) continue;
                    foreach (short bits in new short[] { 16, 24 })
                    {
                        // WAVEFORMATEX, PCM stereo
                        short block = (short)(2 * bits / 8);
                        Marshal.WriteInt16(wf, 0, 1); Marshal.WriteInt16(wf, 2, 2); Marshal.WriteInt32(wf, 4, r);
                        Marshal.WriteInt32(wf, 8, r * block); Marshal.WriteInt16(wf, 12, block); Marshal.WriteInt16(wf, 14, bits);
                        Marshal.WriteInt16(wf, 16, 0);
                        if (client.IsFormatSupported(1 /* exclusive */, wf, out IntPtr closest) == 0) { other.Add(r); break; }
                        if (closest != IntPtr.Zero) Marshal.FreeCoTaskMem(closest);
                    }
                }
            }
            catch { }   // the driver may refuse the query (e.g. device in exclusive use)
            finally { Marshal.FreeCoTaskMem(wf); }
            return new FormatInfo(rate, ch, other);
        }
        finally { Marshal.ReleaseComObject(client); }
    }

    /// <summary>
    /// Set a capture device's Windows default format (Sound settings > device > Properties > Advanced >
    /// Default Format) to stereo PCM at the given rate. Uses IPolicyConfig, the undocumented interface the
    /// Sound control panel itself uses (Windows 7 to 11, no admin rights needed). Throws if Windows refuses.
    /// Changes the setting for every program using the device, as the control panel does.
    /// </summary>
    /// <summary>Whether the driver accepts stereo PCM at this rate in exclusive mode (16 or 24 bit): 0 if not, else the bits.</summary>
    public static short StereoBits(string deviceId, int rate)
    {
        ComEnumerator().GetDevice(deviceId, out var dev);
        var iid = typeof(IAudioClient2).GUID;
        dev.Activate(ref iid, 0x17, IntPtr.Zero, out object o);
        var client = (IAudioClient2)o;
        try
        {
            foreach (short bits in new short[] { 16, 24 })
            {
                IntPtr wf = MakeFormat(rate, 2, bits, false);
                try
                {
                    int hr = client.IsFormatSupported(1 /* exclusive */, wf, out IntPtr closest);
                    if (closest != IntPtr.Zero) Marshal.FreeCoTaskMem(closest);
                    if (hr == 0) return bits;
                }
                finally { Marshal.FreeCoTaskMem(wf); }
            }
            return 0;
        }
        finally { Marshal.ReleaseComObject(client); }
    }

    public static void SetStereoFormat(string deviceId, int rate, short bits = 16)
    {
        var pc = (IPolicyConfig)Activator.CreateInstance(Type.GetTypeFromCLSID(PolicyConfigClsid));
        IntPtr dev = MakeFormat(rate, 2, bits, false), mix = MakeFormat(rate, 2, 32, true);
        try { Marshal.ThrowExceptionForHR(pc.SetDeviceFormat(deviceId, dev, mix)); }
        finally { Marshal.FreeCoTaskMem(dev); Marshal.FreeCoTaskMem(mix); Marshal.ReleaseComObject(pc); }
    }

    // WAVEFORMATEXTENSIBLE (40 bytes), front left + right
    static IntPtr MakeFormat(int rate, short ch, short bits, bool isFloat)
    {
        IntPtr p = Marshal.AllocCoTaskMem(40);
        short block = (short)(ch * bits / 8);
        Marshal.WriteInt16(p, 0, unchecked((short)0xFFFE)); Marshal.WriteInt16(p, 2, ch); Marshal.WriteInt32(p, 4, rate);
        Marshal.WriteInt32(p, 8, rate * block); Marshal.WriteInt16(p, 12, block); Marshal.WriteInt16(p, 14, bits);
        Marshal.WriteInt16(p, 16, 22); Marshal.WriteInt16(p, 18, bits); Marshal.WriteInt32(p, 20, 3);
        var sub = new Guid(isFloat ? "00000003-0000-0010-8000-00aa00389b71" : "00000001-0000-0010-8000-00aa00389b71").ToByteArray();
        Marshal.Copy(sub, 0, p + 24, 16);
        return p;
    }

    /// <summary>(left, right, frames) — the arrays are reused between calls.</summary>
    public event Action<float[], float[], int> DataAvailable;
    public event Action<Exception> Stopped;

    public int SampleRate { get; private set; }
    public int Channels { get; private set; }
    public bool RawActive { get; private set; }
    /// <summary>Whether the driver reports raw-mode support (null = unknown).</summary>
    public bool? RawSupported { get; private set; }
    public string FormatText { get; private set; } = "";

    readonly string _id;
    readonly int _wantRate;
    Thread _thread;
    volatile bool _stop;
    readonly ManualResetEventSlim _ready = new();
    Exception _initError;

    readonly bool _exclusive;

    /// <summary>Exclusive mode opens the hardware directly as stereo PCM at sampleRate, so the Windows default
    /// format (e.g. set to mono by an update) doesn't matter; no other program can use the input meanwhile.</summary>
    public bool Exclusive => _exclusive;

    public WasapiRawCapture(string deviceId, int sampleRate, bool exclusive = false) { _id = deviceId; _wantRate = sampleRate; _exclusive = exclusive; }

    const int BufferNotAligned = unchecked((int)0x88890019);

    /// <summary>Open the device in exclusive mode as stereo PCM (16 or 24 bit), event driven.</summary>
    IAudioClient2 OpenExclusive(IMMDevice dev, out int ch, out int rate, out int bits, out int block, out bool isFloat)
    {
        var iid = typeof(IAudioClient2).GUID;
        dev.Activate(ref iid, 0x17, IntPtr.Zero, out object o);
        var client = (IAudioClient2)o;
        short useBits = 0;
        foreach (short b in new short[] { 16, 24 })
        {
            IntPtr wf = MakeFormat(_wantRate, 2, b, false);
            try
            {
                int hr = client.IsFormatSupported(1, wf, out IntPtr closest);
                if (closest != IntPtr.Zero) Marshal.FreeCoTaskMem(closest);
                if (hr == 0) { useBits = b; break; }
            }
            finally { Marshal.FreeCoTaskMem(wf); }
        }
        if (useBits == 0)
        {
            Marshal.ReleaseComObject(client);
            throw new InvalidOperationException($"the driver doesn't offer stereo PCM at {_wantRate} Hz in exclusive mode.");
        }
        ch = 2; rate = _wantRate; bits = useBits; block = 2 * useBits / 8; isFloat = false;

        IntPtr fmt = MakeFormat(_wantRate, 2, useBits, false);
        try
        {
            client.GetDevicePeriod(out long period, out _);
            try { client.Initialize(1 /* exclusive */, 0x00040000 /* EVENTCALLBACK */, period, period, fmt, IntPtr.Zero); }
            catch (COMException ex) when (ex.HResult == BufferNotAligned)
            {
                // re-initialise with a period that is a whole number of the device's buffer frames
                client.GetBufferSize(out uint frames);
                Marshal.ReleaseComObject(client);
                period = (long)(10_000_000.0 * frames / _wantRate + 0.5);
                dev.Activate(ref iid, 0x17, IntPtr.Zero, out o);
                client = (IAudioClient2)o;
                client.Initialize(1, 0x00040000, period, period, fmt, IntPtr.Zero);
            }
        }
        catch { Marshal.ReleaseComObject(client); throw; }
        finally { Marshal.FreeCoTaskMem(fmt); }
        return client;
    }

    public void Start()
    {
        _stop = false; _initError = null; _ready.Reset();
        _thread = new Thread(Run) { IsBackground = true, Name = "WASAPI capture", Priority = ThreadPriority.Highest };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
        _ready.Wait();
        if (_initError != null) { _thread.Join(1000); throw _initError; }
    }

    public void Stop()
    {
        _stop = true;
        _thread?.Join(2000);
        _thread = null;
    }

    public void Dispose() => Stop();

    void Run()
    {
        IAudioClient2 client = null; IAudioCaptureClient cap = null;
        var evt = new AutoResetEvent(false);
        IntPtr mmcss = IntPtr.Zero;
        Exception fault = null;
        bool started = false;
        try
        {
            ComEnumerator().GetDevice(_id, out var dev);
            RawSupported = QueryRawSupport(dev);
            int tag, ch, rate, bits, block; bool isFloat;
            if (_exclusive)
            {
                client = OpenExclusive(dev, out ch, out rate, out bits, out block, out isFloat);
                RawActive = true;   // exclusive mode bypasses the audio engine and its effects entirely
                SampleRate = rate; Channels = ch;
                FormatText = $"{rate} Hz, {ch} ch, {bits}-bit PCM, exclusive";
            }
            else
            {
            var iid = typeof(IAudioClient2).GUID;
            dev.Activate(ref iid, 0x17 /* CLSCTX_ALL */, IntPtr.Zero, out object o);
            client = (IAudioClient2)o;

            var props = new AudioClientProperties { cbSize = (uint)Marshal.SizeOf<AudioClientProperties>(), eCategory = 0, Options = 1 /* RAW */ };
            try { client.SetClientProperties(ref props); RawActive = true; }
            catch { RawActive = false; }   // pre-8.1 or driver refuses: carry on without raw

            client.GetMixFormat(out IntPtr pf);
            try
            {
                tag = (ushort)Marshal.ReadInt16(pf, 0); ch = (ushort)Marshal.ReadInt16(pf, 2);
                rate = Marshal.ReadInt32(pf, 4); block = (ushort)Marshal.ReadInt16(pf, 12); bits = (ushort)Marshal.ReadInt16(pf, 14);
                isFloat = tag == 3;
                if (tag == 0xFFFE)
                {
                    var sub = Marshal.PtrToStructure<Guid>(pf + 24);
                    isFloat = sub == new Guid("00000003-0000-0010-8000-00aa00389b71");
                }
                SampleRate = rate; Channels = ch;
                FormatText = $"{rate} Hz, {ch} ch, {bits}-bit {(isFloat ? "float" : "PCM")}";
                if (rate != _wantRate)
                    throw new InvalidOperationException($"the device is running at {rate} Hz, not {_wantRate} Hz. Set its default format to {_wantRate} Hz " +
                        "(Sound settings > device > Properties > Advanced) or choose that rate here — Windows resampling would spoil the PPS timing.");
                if (ch < 2) throw new InvalidOperationException("the device delivers only one channel (MONO); a stereo input is needed (L=signal, R=PPS).");
                if (!isFloat && bits != 16 && bits != 24 && bits != 32) throw new InvalidOperationException("unsupported sample format " + FormatText);

                // event-driven, 100 ms engine buffer
                client.Initialize(0 /* shared */, 0x00040000 /* EVENTCALLBACK */, 1_000_000, 0, pf, IntPtr.Zero);
            }
            finally { Marshal.FreeCoTaskMem(pf); }
            }

            client.SetEventHandle(evt.SafeWaitHandle.DangerousGetHandle());
            var ciid = typeof(IAudioCaptureClient).GUID;
            client.GetService(ref ciid, out object co);
            cap = (IAudioCaptureClient)co;

            try { uint task = 0; mmcss = AvSetMmThreadCharacteristics("Pro Audio", ref task); } catch { }
            client.Start(); started = true;
            _ready.Set();

            var l = new float[4800]; var r = new float[4800];
            int bps = bits / 8;
            while (!_stop)
            {
                if (!evt.WaitOne(500)) continue;
                while (true)
                {
                    cap.GetNextPacketSize(out uint pkt);
                    if (pkt == 0) break;
                    cap.GetBuffer(out IntPtr data, out uint nf, out uint flags, out _, out _);
                    int n = (int)nf;
                    if (l.Length < n) { l = new float[n]; r = new float[n]; }
                    if ((flags & 2) != 0) { Array.Clear(l, 0, n); Array.Clear(r, 0, n); }   // AUDCLNT_BUFFERFLAGS_SILENT
                    else Convert(data, n, block, bps, isFloat, l, r);
                    cap.ReleaseBuffer(nf);
                    DataAvailable?.Invoke(l, r, n);
                }
            }
        }
        catch (Exception ex)
        {
            if (!_ready.IsSet) { _initError = ex; _ready.Set(); }
            else fault = ex;
        }
        finally
        {
            try { if (started) client.Stop(); } catch { }
            if (mmcss != IntPtr.Zero) try { AvRevertMmThreadCharacteristics(mmcss); } catch { }
            if (cap != null) Marshal.ReleaseComObject(cap);
            if (client != null) Marshal.ReleaseComObject(client);
            evt.Dispose();
            if (_ready.IsSet && _initError == null) Stopped?.Invoke(fault);
        }
    }

    static unsafe void Convert(IntPtr data, int n, int block, int bps, bool isFloat, float[] l, float[] r)
    {
        byte* p = (byte*)data;
        for (int i = 0; i < n; i++, p += block)
        {
            if (isFloat) { l[i] = ((float*)p)[0]; r[i] = ((float*)p)[1]; }
            else if (bps == 2) { l[i] = ((short*)p)[0] / 32768f; r[i] = ((short*)p)[1] / 32768f; }
            else if (bps == 4) { l[i] = ((int*)p)[0] / 2147483648f; r[i] = ((int*)p)[1] / 2147483648f; }
            else
            {
                l[i] = ((p[0] << 8) | (p[1] << 16) | (p[2] << 24)) / 2147483648f;
                r[i] = ((p[3] << 8) | (p[4] << 16) | (p[5] << 24)) / 2147483648f;
            }
        }
    }

    static bool? QueryRawSupport(IMMDevice dev)
    {
        try
        {
            dev.OpenPropertyStore(0 /* STGM_READ */, out var ps);
            // PKEY_Devices_AudioDevice_RawProcessingSupported
            var key = new PropertyKey { fmtid = new Guid("8943b373-388c-4395-b557-bc6dbaffafdb"), pid = 2 };
            var pv = new byte[24];
            var h = GCHandle.Alloc(pv, GCHandleType.Pinned);
            try
            {
                ps.GetValue(ref key, h.AddrOfPinnedObject());
                ushort vt = BitConverter.ToUInt16(pv, 0);
                bool? res = vt == 11 /* VT_BOOL */ ? BitConverter.ToInt16(pv, 8) != 0 : null;
                Marshal.ReleaseComObject(ps);
                return res;
            }
            finally { h.Free(); }
        }
        catch { return null; }
    }

    // ---------------- COM interop ----------------

    [DllImport("avrt.dll", CharSet = CharSet.Unicode)] static extern IntPtr AvSetMmThreadCharacteristics(string task, ref uint index);
    [DllImport("avrt.dll")] static extern bool AvRevertMmThreadCharacteristics(IntPtr h);

    [StructLayout(LayoutKind.Sequential)]
    struct AudioClientProperties { public uint cbSize; public int bIsOffload; public int eCategory; public int Options; }

    [StructLayout(LayoutKind.Sequential)]
    struct PropertyKey { public Guid fmtid; public int pid; }

    static readonly Guid MMDeviceEnumeratorClsid = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    static readonly Guid PolicyConfigClsid = new("870af99c-171d-4f9e-af0d-e63df40c2bc9");   // CPolicyConfigClient

    // Undocumented (used by the Sound control panel); vtable order matters, only SetDeviceFormat is called.
    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string id, out IntPtr format);
        [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, int useDefault, out IntPtr format);
        [PreserveSig] int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id);
        [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr endpointFormat, IntPtr mixFormat);
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        void GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
        void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        void Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        void OpenPropertyStore(int access, out IPropertyStore store);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        void GetCount(out int count);
        void GetAt(int index, out PropertyKey key);
        void GetValue(ref PropertyKey key, IntPtr pv);
    }

    [ComImport, Guid("726778CD-F60A-4EDA-82DE-E47610CD78AA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioClient2
    {
        // IAudioClient
        void Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
        void GetBufferSize(out uint frames);
        void GetStreamLatency(out long latency);
        void GetCurrentPadding(out uint padding);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        void GetMixFormat(out IntPtr format);
        void GetDevicePeriod(out long defaultPeriod, out long minPeriod);
        void Start();
        void Stop();
        void Reset();
        void SetEventHandle(IntPtr handle);
        void GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
        // IAudioClient2
        void IsOffloadCapable(int category, out int capable);
        void SetClientProperties(ref AudioClientProperties props);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioCaptureClient
    {
        void GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
        void ReleaseBuffer(uint frames);
        void GetNextPacketSize(out uint frames);
    }
}
