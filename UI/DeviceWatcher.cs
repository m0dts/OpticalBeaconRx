using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace OpticalBeaconRx.UI;

/// <summary>
/// Calls Changed (on the UI thread, once per burst of events) when a capture device is plugged in, removed,
/// enabled/disabled, or its Windows default format changes.
/// </summary>
public sealed class DeviceWatcher : IMMNotificationClient, IDisposable
{
    // PKEY_AudioEngine_DeviceFormat: the device's shared-mode format (sample rate, channels)
    static readonly Guid FormatKey = new("f19f064d-082c-4e27-bc73-6882a1bb8e4c");

    readonly MMDeviceEnumerator _en = OpticalBeaconRx.Core.WasapiRawCapture.Enumerator;   // shared: never disposed
    readonly System.Windows.Forms.Timer _debounce = new() { Interval = 700 };
    readonly Control _owner;
    public event Action Changed;

    public DeviceWatcher(Control owner)
    {
        _owner = owner;
        _debounce.Tick += (_, _) => { _debounce.Stop(); Changed?.Invoke(); };
        _en.RegisterEndpointNotificationCallback(this);
    }

    void Poke()
    {
        // Windows calls these on its own thread: hand over to the UI thread, and let a burst settle
        try { if (_owner.IsHandleCreated) _owner.BeginInvoke(() => { _debounce.Stop(); _debounce.Start(); }); } catch { }
    }

    public void OnDeviceStateChanged(string deviceId, DeviceState newState) => Poke();
    public void OnDeviceAdded(string pwstrDeviceId) => Poke();
    public void OnDeviceRemoved(string deviceId) => Poke();
    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId) { }
    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { if (key.formatId == FormatKey) Poke(); }

    public void Dispose()
    {
        try { _en.UnregisterEndpointNotificationCallback(this); } catch { }
        _debounce.Dispose();
    }
}
