using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using VoiceRecorder.Audio;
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
                    foreach (var bits in new[] { 16, 24, 32 })
                    {
                        if (!Formats(rate, new PcmLayout(ch, bits, false)).Any(f => SupportsExclusively(client, f))) continue;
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

    /// <summary>
    /// The ways of writing <paramref name="layout"/> a driver may recognise: the plain format, then
    /// the extensible one. 32-bit integers come as 32 valid bits and as 24 valid bits in a 32-bit
    /// container, the layout most USB audio interfaces use; both read the same, left-justified.
    /// </summary>
    internal static IEnumerable<WaveFormat> Formats(int sampleRate, PcmLayout layout)
    {
        if (layout.IsFloat)
        {
            yield return WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, layout.Channels);
            yield return new WaveFormatExtensible(sampleRate, 32, layout.Channels); // NAudio's 32-bit extensible is float
            yield break;
        }
        yield return new WaveFormat(sampleRate, layout.ContainerBits, layout.Channels);
        if (layout.ContainerBits < 32)
        {
            yield return new WaveFormatExtensible(sampleRate, layout.ContainerBits, layout.Channels);
            yield break;
        }
        yield return IntegerExtensible(sampleRate, layout.Channels, validBits: 32);
        yield return IntegerExtensible(sampleRate, layout.Channels, validBits: 24);
    }

    /// <summary>
    /// A WAVEFORMATEXTENSIBLE for integer PCM in 32-bit containers holding <paramref name="validBits"/>,
    /// written out byte by byte: NAudio's own constructor makes any 32-bit extensible format float.
    /// </summary>
    private static WaveFormat IntegerExtensible(int sampleRate, int channels, int validBits)
    {
        var bytes = new byte[40];
        var w = bytes.AsSpan();
        BinaryPrimitives.WriteUInt16LittleEndian(w, 0xFFFE); // WAVE_FORMAT_EXTENSIBLE
        BinaryPrimitives.WriteUInt16LittleEndian(w[2..], (ushort)channels);
        BinaryPrimitives.WriteInt32LittleEndian(w[4..], sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(w[8..], sampleRate * channels * 4);
        BinaryPrimitives.WriteUInt16LittleEndian(w[12..], (ushort)(channels * 4));
        BinaryPrimitives.WriteUInt16LittleEndian(w[14..], 32);
        BinaryPrimitives.WriteUInt16LittleEndian(w[16..], 22); // the extension's size
        BinaryPrimitives.WriteUInt16LittleEndian(w[18..], (ushort)validBits);
        BinaryPrimitives.WriteInt32LittleEndian(w[20..], channels == 1 ? 0x4 : 0x3); // front centre; front left and right
        new Guid("00000001-0000-0010-8000-00aa00389b71").TryWriteBytes(w[24..]); // KSDATAFORMAT_SUBTYPE_PCM
        var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            return WaveFormat.MarshalFromPtr(handle.AddrOfPinnedObject());
        }
        finally
        {
            handle.Free();
        }
    }

    /// <summary>Whether the driver takes <paramref name="format"/> in exclusive mode; it is only asked, nothing is opened.</summary>
    internal static bool SupportsExclusively(AudioClient client, WaveFormat format)
    {
        try
        {
            return client.IsFormatSupported(AudioClientShareMode.Exclusive, format);
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (COMException e) when (e.HResult != AudioClientErrors.ExclusiveModeNotAllowed)
        {
            // Any other refusal means not this format. A device that has gone fails the shared open
            // that follows too, and is reported as lost there.
            return false;
        }
    }

    public ICaptureStream Open(string deviceId, int sampleRate, int channels, CaptureMode mode, ICaptureSink sink)
    {
        var option = _inputs.FirstOrDefault(o => o.Id == deviceId);
        var name = option?.Name ?? deviceId;
        var effective = CaptureModes.Effective(mode, option?.RawSupported ?? false);
        var note = mode == CaptureMode.Raw && effective != CaptureMode.Raw ? $"{name} has no raw mode, so standard processing is being used." : null;
        return new WasapiCaptureStream(deviceId, name, sampleRate, channels, effective, sink, note);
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

    /// <param name="modeNote">Why <paramref name="mode"/> isn't what was asked for, when it was already settled (Raw on a device without it).</param>
    public WasapiCaptureStream(string deviceId, string deviceName, int sampleRate, int channels, CaptureMode mode, ICaptureSink sink,
        string? modeNote = null)
    {
        DeviceId = deviceId;
        DeviceName = deviceName;
        EffectiveMode = mode;
        ModeNote = modeNote;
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

    /// <summary>Settled before the constructor returns: Exclusive becomes Standard where it can't be had.</summary>
    public CaptureMode EffectiveMode { get; private set; }

    public string? ModeNote { get; private set; }

    private void Run(int sampleRate, int channels, ICaptureSink sink)
    {
        MMDeviceEnumerator? enumerator = null;
        MMDevice? device = null;
        AudioClient? client = null;
        try
        {
            AudioCaptureClient capture;
            int blockAlign;
            PcmLayout? native = null; // exclusive: the device's own layout, converted here
            try
            {
                enumerator = new MMDeviceEnumerator();
                device = enumerator.GetDevice(DeviceId);
                if (device.State != DeviceState.Active) throw new CaptureDeviceLostException($"{DeviceName} isn't connected.");
                if (EffectiveMode == CaptureMode.Exclusive)
                {
                    (client, native, var refusal) = OpenExclusive(device, sampleRate, channels);
                    if (native is null)
                    {
                        EffectiveMode = CaptureMode.Standard;
                        ModeNote = $"{refusal}, so the recording is shared, as in Standard mode.";
                        AppLog.Info($"Exclusive capture from {DeviceName} refused: {refusal}");
                    }
                }
                if (native is { } layout)
                {
                    blockAlign = layout.Channels * layout.ContainerBits / 8;
                    AppLog.Info($"Exclusive capture from {DeviceName}: {sampleRate} Hz, {layout.Channels} ch, {layout.ContainerBits}-bit{(layout.IsFloat ? " float" : "")}");
                }
                else
                {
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
                }
                capture = client!.AudioCaptureClient;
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
            var converted = Array.Empty<float>();
            var lastData = DateTime.UtcNow;
            while (!_stopping)
            {
                // Shared mode signals each packet; exclusive mode is polled, a fraction of its buffer at a time.
                _ready.WaitOne(native is null ? 500 : 10);
                if (_stopping) break;
                var gotData = false;
                // GetNextPacketSize works for shared streams only; an exclusive one says what is waiting
                // through the client's padding.
                while (!_stopping && (native is null ? capture.GetNextPacketSize() : client.CurrentPadding) > 0)
                {
                    using var lease = capture.GetBufferLease(blockAlign);
                    var samples = lease.FrameCount * channels;
                    if ((lease.Flags & AudioClientBufferFlags.Silent) != 0)
                    {
                        if (silence.Length < samples) silence = new float[samples];
                        sink.OnAudio(this, silence.AsSpan(0, samples));
                    }
                    else if (native is { } layout)
                    {
                        if (converted.Length < samples) converted = new float[samples];
                        SampleConvert.FromPcm(lease.Buffer, layout, lease.FrameCount, converted, channels);
                        sink.OnAudio(this, converted.AsSpan(0, samples));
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

    /// <summary>
    /// Opens <paramref name="device"/> for this app alone at <paramref name="sampleRate"/>, in the
    /// first layout its hardware takes: the recording's channel count first, then the other; 24-bit,
    /// then 16-bit integers, then 32-bit float. Polled rather than event driven: an event-driven
    /// exclusive buffer is a single device period (about 10 ms), which a busy moment overruns, while
    /// a polled one can hold 200 ms, like the shared stream's.
    /// </summary>
    /// <returns>The client, started by the caller, and the layout it delivers; or no layout and why not.</returns>
    private (AudioClient? Client, PcmLayout? Layout, string Refusal) OpenExclusive(MMDevice device, int sampleRate, int channels)
    {
        // Windows gives exclusive streams priority over shared ones by default: taking the device
        // would cut off an app already recording from it (a call, say), so it isn't taken then.
        if (InUseByAnotherApp(device)) return (null, null, $"{DeviceName} is in use by another app");
        var layouts = (channels == 1 ? [1, 2] : new[] { 2, 1 }).SelectMany(ch => new[]
        {
            new PcmLayout(ch, 24, false), new PcmLayout(ch, 32, false), new PcmLayout(ch, 16, false), new PcmLayout(ch, 32, true),
        });
        var client = device.CreateAudioClient();
        int? refused = null; // what Initialize said of a layout IsFormatSupported had accepted
        try
        {
            foreach (var layout in layouts)
            {
                foreach (var format in WasapiBackend.Formats(sampleRate, layout))
                {
                    if (!WasapiBackend.SupportsExclusively(client, format)) continue;
                    try
                    {
                        InitializeExclusive(ref client, device, format, sampleRate, BufferHns);
                    }
                    catch (COMException e) when (e.HResult == AudioClientErrors.DeviceInUse)
                    {
                        client.Dispose();
                        return (null, null, $"{DeviceName} is in use by another app");
                    }
                    catch (COMException e) when (e.HResult != AudioClientErrors.ExclusiveModeNotAllowed)
                    {
                        // Some drivers accept a format when asked and refuse it when opened: try the
                        // next, on a new client (one can't be initialised twice). A device that has
                        // gone fails the shared open after this too, and is reported as lost there.
                        refused = e.HResult;
                        client.Dispose();
                        client = device.CreateAudioClient();
                        continue;
                    }
                    var ready = client;
                    client = null!;
                    return (ready, layout, "");
                }
            }
            client.Dispose();
            return (null, null, refused is { } hr
                ? $"{DeviceName} wouldn't open for this app alone at {AudioFormatSpec.HzLabel(sampleRate)} (error 0x{hr:X8})"
                : $"{DeviceName}'s hardware doesn't run at {AudioFormatSpec.HzLabel(sampleRate)}");
        }
        catch (COMException e) when (e.HResult == AudioClientErrors.ExclusiveModeNotAllowed)
        {
            client?.Dispose();
            return (null, null, $"Windows doesn't allow apps exclusive use of {DeviceName} (Sound settings › the microphone's properties › Advanced)");
        }
        catch
        {
            client?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Whether another process has an active capture session on <paramref name="device"/>. False
    /// when that can't be told: then exclusive use is asked for and Windows decides.
    /// </summary>
    private static bool InUseByAnotherApp(MMDevice device)
    {
        try
        {
            var sessions = device.AudioSessionManager.Sessions;
            var self = (uint)Environment.ProcessId;
            for (var i = 0; i < sessions.Count; i++)
            {
                using var session = sessions[i];
                if (session.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive && session.GetProcessID != self)
                    return true;
            }
            return false;
        }
        catch (Exception e) when (e is COMException or InvalidCastException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Initialises <paramref name="client"/> exclusively. A driver that wants the buffer a whole number
    /// of its periods says so with AUDCLNT_E_BUFFER_SIZE_NOT_ALIGNED and the size it would take; the
    /// client can't be initialised twice, so a new one is made for the second try.
    /// </summary>
    private static void InitializeExclusive(ref AudioClient client, MMDevice device, WaveFormat format, int sampleRate, long bufferHns)
    {
        try
        {
            client.Initialize(AudioClientShareMode.Exclusive, AudioClientStreamFlags.NoPersist, bufferHns, 0, format, Guid.Empty);
        }
        catch (COMException e) when (e.HResult == AudioClientErrors.BufferSizeNotAligned)
        {
            var frames = client.BufferSize;
            client.Dispose();
            client = device.CreateAudioClient();
            var aligned = (long)(10_000_000.0 * frames / sampleRate + 0.5);
            client.Initialize(AudioClientShareMode.Exclusive, AudioClientStreamFlags.NoPersist, aligned, 0, format, Guid.Empty);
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
        const int AUDCLNT_E_SERVICE_NOT_RUNNING = unchecked((int)0x88890010);
        const int AUDCLNT_E_RESOURCES_INVALIDATED = unchecked((int)0x88890026);
        if (e is AudioDeviceDisconnectedException) return new CaptureDeviceLostException($"{deviceName} was disconnected.", e);
        return e.HResult switch
        {
            E_ACCESSDENIED => new MicrophoneAccessDeniedException(),
            E_NOTFOUND or AUDCLNT_E_DEVICE_INVALIDATED or AUDCLNT_E_ENDPOINT_CREATE_FAILED
                or AUDCLNT_E_RESOURCES_INVALIDATED or AUDCLNT_E_SERVICE_NOT_RUNNING =>
                new CaptureDeviceLostException($"{deviceName} was disconnected or reconfigured.", e),
            AudioClientErrors.DeviceInUse => new IOException($"{deviceName} is being used exclusively by another app.", e),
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

/// <summary>The AUDCLNT_E_ errors the capture code tells apart.</summary>
internal static class AudioClientErrors
{
    public const int DeviceInUse = unchecked((int)0x8889000A);
    public const int ExclusiveModeNotAllowed = unchecked((int)0x8889000E);
    public const int BufferSizeNotAligned = unchecked((int)0x88890019);
}
