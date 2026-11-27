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

    /// <summary>Active capture endpoints (WASAPI friendly names, not truncated like WinMM ones).</summary>
    public static List<DeviceInfo> Devices()
    {
        var list = new List<DeviceInfo>();
        using var en = new NAudio.CoreAudioApi.MMDeviceEnumerator();
        foreach (var d in en.EnumerateAudioEndPoints(NAudio.CoreAudioApi.DataFlow.Capture, NAudio.CoreAudioApi.DeviceState.Active))
            list.Add(new DeviceInfo(d.ID, d.FriendlyName));
        return list;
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

    public WasapiRawCapture(string deviceId, int sampleRate) { _id = deviceId; _wantRate = sampleRate; }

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
            var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            en.GetDevice(_id, out var dev);
            var iid = typeof(IAudioClient2).GUID;
            dev.Activate(ref iid, 0x17 /* CLSCTX_ALL */, IntPtr.Zero, out object o);
            client = (IAudioClient2)o;

            RawSupported = QueryRawSupport(dev);
            var props = new AudioClientProperties { cbSize = (uint)Marshal.SizeOf<AudioClientProperties>(), eCategory = 0, Options = 1 /* RAW */ };
            try { client.SetClientProperties(ref props); RawActive = true; }
            catch { RawActive = false; }   // pre-8.1 or driver refuses: carry on without raw

            client.GetMixFormat(out IntPtr pf);
            int tag, ch, rate, bits, block; bool isFloat;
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

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumeratorCom { }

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
