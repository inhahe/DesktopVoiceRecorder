using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using VoiceRecorder.Devices;
using VoiceRecorder.Formats;

namespace VoiceRecorder.Capture;

/// <summary>
/// Capture devices through WASAPI (Windows' Core Audio).
/// </summary>
/// <remarks>
/// <para>Every COM object here is created and used on thread-pool (MTA) threads, never on the UI's
/// STA thread, so no call is marshalled through a message loop and none can deadlock on one.</para>
/// <para>The device list is a snapshot, rebuilt in the background shortly after Windows reports a
/// change (several notifications usually arrive together, so they are coalesced), then announced
/// through <see cref="InputsChanged"/>. Reading it costs nothing, which matters because the UI reads
/// it on every refresh.</para>
/// </remarks>
public sealed class WasapiBackend : IAudioBackend
{
    private static readonly PropertyKey EnumeratorNameKey = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 24);
    private static readonly PropertyKey RawSupportedKey = new(new Guid("8943b373-388c-4395-b557-bc6dbaffafdb"), 2);

    private readonly MMDeviceEnumerator _enumerator;
    private readonly MMDeviceNotificationClient _notifications;
    private readonly Timer _debounce;
    private readonly object _refreshLock = new();
    private readonly ConcurrentDictionary<string, (int Rate, int Channels, IReadOnlyList<int> Rates, int NativeChannels)> _nativeCache = new();
    private volatile IReadOnlyList<InputOption> _inputs = [];
    private bool _disposed;

    public WasapiBackend()
    {
        (_enumerator, _notifications) = Task.Run(() =>
        {
            var enumerator = new MMDeviceEnumerator();
            var client = enumerator.CreateNotificationClient(useSynchronizationContext: false);
            return (enumerator, client);
        }).GetAwaiter().GetResult();
        _debounce = new Timer(_ => Refresh(), null, Timeout.Infinite, Timeout.Infinite);
        _notifications.DeviceAdded += (_, _) => ScheduleRefresh();
        _notifications.DeviceRemoved += (_, _) => ScheduleRefresh();
        _notifications.DeviceStateChanged += (_, _) => ScheduleRefresh();
        _notifications.DefaultDeviceChanged += (_, _) => ScheduleRefresh();
        // Renames and format changes (a new "Default Format" in Sound settings changes the rate advice).
        _notifications.PropertyValueChanged += (_, _) => ScheduleRefresh();
        Task.Run(Refresh).GetAwaiter().GetResult();
    }

    public IReadOnlyList<InputOption> Inputs => _inputs;

    public event Action? InputsChanged;

    private void ScheduleRefresh()
    {
        try { _debounce.Change(150, Timeout.Infinite); } catch (ObjectDisposedException) { }
    }

    private void Refresh()
    {
        lock (_refreshLock)
        {
            if (_disposed) return;
            IReadOnlyList<InputOption> inputs;
            try
            {
                inputs = Enumerate();
            }
            catch (Exception e)
            {
                // The audio service restarting, say. This runs on a timer thread, where an exception
                // would end the process; the next notification refreshes again.
                AppLog.Error("Listing capture devices failed", e);
                return;
            }
            if (Same(inputs, _inputs)) return;
            _inputs = inputs;
        }
        InputsChanged?.Invoke();
    }

    private static bool Same(IReadOnlyList<InputOption> a, IReadOnlyList<InputOption> b) =>
        a.Count == b.Count && a.Zip(b).All(p => p.First == p.Second with { NativeRates = p.First.NativeRates });

    private List<InputOption> Enumerate()
    {
        var defaultId = _enumerator.TryGetDefaultAudioEndpoint(DataFlow.Capture, Role.Console, out var def) ? def!.ID : null;
        def?.Dispose();
        var result = new List<InputOption>();
        foreach (var device in _enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
        {
            using (device)
            {
                try
                {
                    result.Add(Describe(device, device.ID == defaultId));
                }
                catch (Exception e)
                {
                    // Went away while being described (its notification is on its way), or its driver
                    // answered something unexpected. Either way one device must not cost the list.
                    AppLog.Error($"Couldn't describe capture device {SafeId(device)}", e);
                }
            }
        }
        return result;
    }

    private static string SafeId(MMDevice device)
    {
        try
        {
            return device.ID;
        }
        catch (Exception)
        {
            return "(unknown)";
        }
    }

    private InputOption Describe(MMDevice device, bool isDefault)
    {
        var props = device.Properties;
        var enumerator = props.Contains(EnumeratorNameKey) ? props[EnumeratorNameKey].Value as string : null;
        var raw = props.Contains(RawSupportedKey) && props[RawSupportedKey].Value is true;
        int mixRate = 0, mixChannels = 0;
        IReadOnlyList<int> nativeRates = [];
        var nativeChannels = 0;
        using (var client = device.CreateAudioClient())
        {
            var mix = client.MixFormat;
            mixRate = mix.SampleRate;
            mixChannels = mix.Channels;
            var key = device.ID;
            if (_nativeCache.TryGetValue(key, out var cached) && cached.Rate == mixRate && cached.Channels == mixChannels)
            {
                (nativeRates, nativeChannels) = (cached.Rates, cached.NativeChannels);
            }
            else
            {
                (nativeRates, nativeChannels) = ProbeNative(client);
                _nativeCache[key] = (mixRate, mixChannels, nativeRates, nativeChannels);
            }
        }
        return new InputOption(device.ID, device.FriendlyName, InputDevices.BusFromEnumerator(enumerator),
            mixRate, mixChannels, nativeChannels, raw, isDefault)
        {
            NativeRates = nativeRates,
        };
    }

    /// <summary>
    /// What the hardware accepts natively, asked of the driver in exclusive mode. Nothing is opened:
    /// IsFormatSupported only asks. A driver or policy that refuses exclusive mode yields "unknown".
    /// </summary>
    private static (IReadOnlyList<int> Rates, int Channels) ProbeNative(AudioClient client)
    {
        var rates = new SortedSet<int>();
        var channels = 0;
        try
        {
            foreach (var rate in AudioFormatSpec.SampleRateCandidates)
                foreach (var ch in new[] { 1, 2 })
                    foreach (var bits in new[] { 16, 24 })
                    {
                        if (!Supports(client, new WaveFormat(rate, bits, ch)) && !Supports(client, new WaveFormatExtensible(rate, bits, ch)))
                            continue;
                        rates.Add(rate);
                        channels = Math.Max(channels, ch);
                        break;
                    }
        }
        catch (Exception)
        {
            return ([], 0); // optional information: a refusal of any kind means "unknown"
        }
        return (rates.ToList(), channels);
    }

    private static bool Supports(AudioClient client, WaveFormat format)
    {
        try
        {
            return client.IsFormatSupported(AudioClientShareMode.Exclusive, format);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public ICaptureStream Open(string deviceId, int sampleRate, int channels, CaptureMode mode, ICaptureSink sink)
    {
        var option = _inputs.FirstOrDefault(o => o.Id == deviceId);
        return new WasapiCaptureStream(deviceId, option?.Name ?? deviceId, sampleRate, channels,
            CaptureModes.Effective(mode, option?.RawSupported ?? false), sink);
    }

    public void Dispose()
    {
        lock (_refreshLock) _disposed = true;
        _debounce.Dispose();
        Task.Run(() =>
        {
            _notifications.Dispose();
            _enumerator.Dispose();
        }).Wait(TimeSpan.FromSeconds(2));
    }
}

/// <summary>
/// One shared-mode WASAPI capture stream, event driven, on a thread of its own. Asks Windows to
/// convert to exactly the recording's rate and channel count, as 32-bit float.
/// </summary>
internal sealed class WasapiCaptureStream : ICaptureStream
{
    private const long BufferHns = 2_000_000; // 200 ms of engine buffer
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(3);

    private readonly Thread _thread;
    private readonly ManualResetEventSlim _opened = new();
    private readonly AutoResetEvent _ready = new(false);
    private volatile bool _stopping;
    private Exception? _openError;

    public WasapiCaptureStream(string deviceId, string deviceName, int sampleRate, int channels, CaptureMode mode, ICaptureSink sink)
    {
        DeviceId = deviceId;
        DeviceName = deviceName;
        EffectiveMode = mode;
        _thread = new Thread(() => Run(sampleRate, channels, sink))
        {
            Name = "wasapi-capture",
            IsBackground = true,
            Priority = ThreadPriority.Highest,
        };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
        _opened.Wait();
        if (_openError is not null)
        {
            _thread.Join();
            _ready.Dispose();
            _opened.Dispose();
            throw _openError;
        }
    }

    public string DeviceId { get; }

    public string DeviceName { get; }

    public CaptureMode EffectiveMode { get; }

    private void Run(int sampleRate, int channels, ICaptureSink sink)
    {
        MMDeviceEnumerator? enumerator = null;
        MMDevice? device = null;
        AudioClient? client = null;
        try
        {
            AudioCaptureClient capture;
            int blockAlign;
            try
            {
                enumerator = new MMDeviceEnumerator();
                device = enumerator.GetDevice(DeviceId);
                if (device.State != DeviceState.Active) throw new CaptureDeviceLostException($"{DeviceName} isn't connected.");
                client = device.CreateAudioClient();
                if (client.SupportsAudioClient2)
                {
                    switch (EffectiveMode)
                    {
                        case CaptureMode.Raw:
                            client.SetClientProperties(AudioStreamCategory.Other, AudioClientStreamOptions.Raw);
                            break;
                        case CaptureMode.Voice:
                            client.SetClientProperties(AudioStreamCategory.Communications);
                            break;
                    }
                }
                var format = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
                blockAlign = format.BlockAlign;
                client.Initialize(AudioClientShareMode.Shared,
                    AudioClientStreamFlags.EventCallback | AudioClientStreamFlags.AutoConvertPcm |
                    AudioClientStreamFlags.SrcDefaultQuality | AudioClientStreamFlags.NoPersist,
                    BufferHns, 0, format, Guid.Empty);
                client.SetEventHandle(_ready.SafeWaitHandle.DangerousGetHandle());
                capture = client.AudioCaptureClient;
                client.Start();
            }
            catch (Exception e)
            {
                _openError = Translate(e, DeviceName);
                return;
            }
            finally
            {
                _opened.Set();
            }

            var silence = Array.Empty<float>();
            var lastData = DateTime.UtcNow;
            while (!_stopping)
            {
                _ready.WaitOne(500);
                if (_stopping) break;
                var gotData = false;
                for (var packet = capture.GetNextPacketSize(); packet > 0 && !_stopping; packet = capture.GetNextPacketSize())
                {
                    using var lease = capture.GetBufferLease(blockAlign);
                    var samples = lease.FrameCount * channels;
                    if ((lease.Flags & AudioClientBufferFlags.Silent) != 0)
                    {
                        if (silence.Length < samples) silence = new float[samples];
                        sink.OnAudio(this, silence.AsSpan(0, samples));
                    }
                    else
                    {
                        sink.OnAudio(this, MemoryMarshal.Cast<byte, float>(lease.Buffer)[..samples]);
                    }
                    gotData = true;
                }
                if (gotData) lastData = DateTime.UtcNow;
                else if (DateTime.UtcNow - lastData > StallTimeout)
                    throw new CaptureDeviceLostException($"{DeviceName} stopped delivering audio.");
            }
        }
        catch (Exception e) when (!_stopping)
        {
            sink.OnStreamEnded(this, Translate(e, DeviceName));
        }
        catch
        {
            // Stopping anyway; an error on the way out has nothing to report.
        }
        finally
        {
            try { client?.Stop(); } catch (Exception) { }
            client?.Dispose();
            device?.Dispose();
            enumerator?.Dispose();
        }
    }

    /// <summary>Maps Core Audio's errors onto the three cases the recorder treats differently.</summary>
    internal static Exception Translate(Exception e, string deviceName)
    {
        if (e is CaptureDeviceLostException or MicrophoneAccessDeniedException) return e;
        const int E_ACCESSDENIED = unchecked((int)0x80070005);
        const int E_NOTFOUND = unchecked((int)0x80070490);
        const int AUDCLNT_E_DEVICE_INVALIDATED = unchecked((int)0x88890004);
        const int AUDCLNT_E_ENDPOINT_CREATE_FAILED = unchecked((int)0x8889000F); // Initialize on a device unplugged or reconfigured meanwhile
        const int AUDCLNT_E_DEVICE_IN_USE = unchecked((int)0x8889000A);
        const int AUDCLNT_E_SERVICE_NOT_RUNNING = unchecked((int)0x88890010);
        const int AUDCLNT_E_RESOURCES_INVALIDATED = unchecked((int)0x88890026);
        if (e is AudioDeviceDisconnectedException) return new CaptureDeviceLostException($"{deviceName} was disconnected.", e);
        return e.HResult switch
        {
            E_ACCESSDENIED => new MicrophoneAccessDeniedException(),
            E_NOTFOUND or AUDCLNT_E_DEVICE_INVALIDATED or AUDCLNT_E_ENDPOINT_CREATE_FAILED
                or AUDCLNT_E_RESOURCES_INVALIDATED or AUDCLNT_E_SERVICE_NOT_RUNNING =>
                new CaptureDeviceLostException($"{deviceName} was disconnected or reconfigured.", e),
            AUDCLNT_E_DEVICE_IN_USE => new IOException($"{deviceName} is being used exclusively by another app.", e),
            _ when e is UnauthorizedAccessException => new MicrophoneAccessDeniedException(),
            _ => e,
        };
    }

    public void Dispose()
    {
        if (_stopping) return;
        _stopping = true;
        _ready.Set();
        if (Thread.CurrentThread == _thread) return;
        // The handle belongs to WASAPI until the thread has stopped and released the client.
        if (_thread.Join(TimeSpan.FromSeconds(3)))
        {
            _ready.Dispose();
            _opened.Dispose();
        }
    }
}
