using System.Runtime.InteropServices;

namespace Win10MediaOsd;

/// <summary>
/// Event-driven Windows Core Audio service using COM callbacks (zero polling).
/// Tracks default render endpoint volume/mute and handles default device switches.
/// </summary>
internal sealed class AudioVolumeService : IDisposable
{
    private const int ERender = 0;
    private const int EConsole = 0;
    private const uint ClsCtxAll = 0x17;

    private readonly object _lock = new();
    private readonly Guid _appEventContext = new("A4E6F0C2-8B1D-4D5A-9F7E-112233445566");

    private IMMDeviceEnumerator? _enumerator;
    private IMMDevice? _device;
    private IAudioEndpointVolume? _endpointVolume;
    private EndpointVolumeCallback? _volumeCallback;
    private DeviceNotificationClient? _notificationClient;
    private bool _disposed;

    public int VolumePercent { get; private set; }
    public bool IsMuted { get; private set; }

    public event Action<int, bool>? VolumeChanged;

    public AudioVolumeService()
    {
        try
        {
            Type? enumeratorType = Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"));
            if (enumeratorType is null) return;

            _enumerator = (IMMDeviceEnumerator?)Activator.CreateInstance(enumeratorType);
            if (_enumerator is null) return;

            _notificationClient = new DeviceNotificationClient(this);
            _enumerator.RegisterEndpointNotificationCallback(_notificationClient);

            AttachToDefaultEndpoint();
        }
        catch
        {
            // Audio endpoint may be unavailable on headless/no-audio systems.
        }
    }

    public void SetVolumePercent(int percent)
    {
        int clamped = Math.Clamp(percent, 0, 100);
        IAudioEndpointVolume? endpoint;
        lock (_lock)
        {
            endpoint = _endpointVolume;
        }
        if (endpoint is null) return;

        try
        {
            Guid ctx = _appEventContext;
            endpoint.SetMasterVolumeLevelScalar(clamped / 100f, ref ctx);
            if (clamped > 0 && IsMuted)
            {
                endpoint.SetMute(false, ref ctx);
            }
        }
        catch
        {
            // Ignore transient COM errors during device transitions.
        }
    }

    public void ToggleMute()
    {
        IAudioEndpointVolume? endpoint;
        lock (_lock)
        {
            endpoint = _endpointVolume;
        }
        if (endpoint is null) return;

        try
        {
            Guid ctx = _appEventContext;
            endpoint.SetMute(!IsMuted, ref ctx);
        }
        catch
        {
            // Ignore transient COM errors during device transitions.
        }
    }

    private void AttachToDefaultEndpoint()
    {
        lock (_lock)
        {
            if (_disposed || _enumerator is null) return;

            DetachEndpointLocked();

            try
            {
                int hr = _enumerator.GetDefaultAudioEndpoint(ERender, EConsole, out IMMDevice? device);
                if (hr != 0 || device is null) return;

                _device = device;
                Guid iidEndpointVolume = typeof(IAudioEndpointVolume).GUID;
                hr = _device.Activate(ref iidEndpointVolume, ClsCtxAll, IntPtr.Zero, out object? obj);
                if (hr != 0 || obj is not IAudioEndpointVolume endpointVolume)
                {
                    ReleaseCom(ref _device);
                    return;
                }

                _endpointVolume = endpointVolume;
                _volumeCallback = new EndpointVolumeCallback(this);
                _endpointVolume.RegisterControlChangeNotify(_volumeCallback);

                if (_endpointVolume.GetMasterVolumeLevelScalar(out float scalar) == 0)
                {
                    VolumePercent = Math.Clamp((int)Math.Round(scalar * 100f), 0, 100);
                }
                if (_endpointVolume.GetMute(out bool muted) == 0)
                {
                    IsMuted = muted;
                }
            }
            catch
            {
                DetachEndpointLocked();
            }
        }
    }

    private void DetachEndpointLocked()
    {
        if (_endpointVolume is not null && _volumeCallback is not null)
        {
            try { _endpointVolume.UnregisterControlChangeNotify(_volumeCallback); } catch { }
        }
        _volumeCallback = null;
        ReleaseCom(ref _endpointVolume);
        ReleaseCom(ref _device);
    }

    private void HandleVolumeNotify(int volumePercent, bool isMuted)
    {
        VolumePercent = volumePercent;
        IsMuted = isMuted;
        VolumeChanged?.Invoke(volumePercent, isMuted);
    }

    private void HandleDefaultDeviceChanged()
    {
        if (_disposed) return;
        ThreadPool.UnsafeQueueUserWorkItem(static state =>
        {
            var svc = (AudioVolumeService)state!;
            svc.AttachToDefaultEndpoint();
            svc.VolumeChanged?.Invoke(svc.VolumePercent, svc.IsMuted);
        }, this);
    }

    private static void ReleaseCom<T>(ref T? comObj) where T : class
    {
        if (comObj is not null)
        {
            try
            {
                if (Marshal.IsComObject(comObj))
                {
                    Marshal.ReleaseComObject(comObj);
                }
            }
            catch { }
            comObj = null;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;

            DetachEndpointLocked();

            if (_enumerator is not null && _notificationClient is not null)
            {
                try { _enumerator.UnregisterEndpointNotificationCallback(_notificationClient); } catch { }
            }
            _notificationClient = null;
            ReleaseCom(ref _enumerator);
        }
    }

    private sealed class EndpointVolumeCallback(AudioVolumeService owner) : IAudioEndpointVolumeCallback
    {
        public int OnNotify(IntPtr pNotifyData)
        {
            if (pNotifyData == IntPtr.Zero) return 0;

            // AUDIO_VOLUME_NOTIFICATION_DATA:
            // offset 0:  Guid guidEventContext (16 bytes)
            // offset 16: BOOL bMuted (4 bytes)
            // offset 20: float fMasterVolume (4 bytes)
            bool muted = Marshal.ReadInt32(pNotifyData, 16) != 0;
            int rawFloat = Marshal.ReadInt32(pNotifyData, 20);
            float scalar = BitConverter.Int32BitsToSingle(rawFloat);
            int percent = Math.Clamp((int)Math.Round(scalar * 100f), 0, 100);

            owner.HandleVolumeNotify(percent, muted);
            return 0;
        }
    }

    private sealed class DeviceNotificationClient(AudioVolumeService owner) : IMMNotificationClient
    {
        public int OnDeviceStateChanged(string deviceId, uint newState) => 0;
        public int OnDeviceAdded(string pwstrDeviceId) => 0;
        public int OnDeviceRemoved(string deviceId) => 0;

        public int OnDefaultDeviceChanged(int flow, int role, string? pwstrDefaultDeviceId)
        {
            if (flow == ERender && role == EConsole)
            {
                owner.HandleDefaultDeviceChanged();
            }
            return 0;
        }

        public int OnPropertyValueChanged(string pwstrDeviceId, PROPERTYKEY key) => 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(int dataFlow, uint dwStateMask, out IntPtr ppDevices);

        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? ppEndpoint);

        [PreserveSig]
        int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice? ppDevice);

        [PreserveSig]
        int RegisterEndpointNotificationCallback(IMMNotificationClient pClient);

        [PreserveSig]
        int UnregisterEndpointNotificationCallback(IMMNotificationClient pClient);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(
            ref Guid iid,
            uint dwClsCtx,
            IntPtr pActivationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object? ppInterface);
    }

    [ComImport]
    [Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig]
        int RegisterControlChangeNotify(IAudioEndpointVolumeCallback pNotify);

        [PreserveSig]
        int UnregisterControlChangeNotify(IAudioEndpointVolumeCallback pNotify);

        [PreserveSig]
        int GetChannelCount(out uint pnChannelCount);

        [PreserveSig]
        int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);

        [PreserveSig]
        int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);

        [PreserveSig]
        int GetMasterVolumeLevel(out float pfLevelDB);

        [PreserveSig]
        int GetMasterVolumeLevelScalar(out float pfLevel);

        [PreserveSig]
        int SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext);

        [PreserveSig]
        int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext);

        [PreserveSig]
        int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);

        [PreserveSig]
        int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);

        [PreserveSig]
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid pguidEventContext);

        [PreserveSig]
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }

    [ComImport]
    [Guid("657804FA-D6AD-4496-8A60-352752AF4F89")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolumeCallback
    {
        [PreserveSig]
        int OnNotify(IntPtr pNotifyData);
    }

    [ComImport]
    [Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMNotificationClient
    {
        [PreserveSig]
        int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string deviceId, uint newState);

        [PreserveSig]
        int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);

        [PreserveSig]
        int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string deviceId);

        [PreserveSig]
        int OnDefaultDeviceChanged(int flow, int role, [MarshalAs(UnmanagedType.LPWStr)] string? pwstrDefaultDeviceId);

        [PreserveSig]
        int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, PROPERTYKEY key);
    }
}
