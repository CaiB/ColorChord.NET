using ColorChord.NET.API;
using ColorChord.NET.API.Config;
using ColorChord.NET.API.NoteFinder;
using ColorChord.NET.API.Sources;
using ColorChord.NET.API.Utility;
using ColorChord.NET.Config;
using ColorChord.NET.Outputs.DisplayD3D12Support;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vannatech.CoreAudio.Constants;
using Vannatech.CoreAudio.Enumerations;
using Vannatech.CoreAudio.Externals;
using Vannatech.CoreAudio.Interfaces;
using Vannatech.CoreAudio.Structures;

namespace ColorChord.NET.Sources;

// TODO: If another application (wrongfully) submits audio samples > 1.0 to WASAPI, this causes uncorrectable errors in the Gen2DFT

public class WASAPILoopback : IAudioSource
{
    private const CLSCTX CLSCTX_ALL = CLSCTX.CLSCTX_INPROC_SERVER | CLSCTX.CLSCTX_INPROC_HANDLER | CLSCTX.CLSCTX_LOCAL_SERVER | CLSCTX.CLSCTX_REMOTE_SERVER;
    private static readonly Guid FriendlyNamePKEY = new(0xa45c254e, 0xdf1c, 0x4efd, 0x80, 0x20, 0x67, 0xd1, 0x46, 0xa8, 0x50, 0xe0);
    private const int FriendlyNamePKEY_PID = 14;
    private const bool FORCE_DEFAULT_FORMAT = false;

    public string Name { get; private init; }
    private NoteFinderCommon? NoteFinder;

    [ConfigString("Device", "default")]
    private readonly string DesiredDevice = "default";

    [ConfigBool("ShowDeviceInfo", true)]
    private readonly bool PrintDeviceInfo = true;

    public ulong LastBufferArrivalTime;
    public ulong BufferPeriodTimerTicks;
    private uint SystemBufferLength;
    
    private bool KeepGoing = true;
    private Thread? ProcessThread;

    private IMMDeviceEnumerator? DeviceEnumerator;
    private IMMNotificationClient? NotificationClientInst;
    protected bool DeviceIsCapture;
    private IAudioClient3? Client;
    private IAudioCaptureClient? CaptureClient;
    private WaveFormatExtensible MixFormat;
    private bool FormatIsPCM;
    private AutoResetEvent? AudioEvent;
    private GCHandle AudioEventHandle;
    private readonly Lock DeviceChangeLock = new();

    public WASAPILoopback(string name, Dictionary<string, object> config)
    {
        this.Name = name;
        Configurer.Configure(this, config);
    }

    public void AttachNoteFinder(NoteFinderCommon noteFinder) => this.NoteFinder = noteFinder;

    public void Start() => Start(false);
    public void Start(bool restarting)
    {
        if (!restarting)
        {
            if (!OperatingSystem.IsWindows()) { throw new InvalidOperationException($"{nameof(WASAPILoopback)} is only supported on Windows. Use another audio source type, such as {nameof(CNFABinding)}, on other platforms."); }
            Type? DeviceEnumeratorType = Type.GetTypeFromCLSID(new Guid(ComCLSIDs.MMDeviceEnumeratorCLSID));
            if (DeviceEnumeratorType == null) { Log.Error("Couldn't get device enumerator type info."); return; }
            this.DeviceEnumerator = (IMMDeviceEnumerator?)Activator.CreateInstance(DeviceEnumeratorType);
            if (this.DeviceEnumerator == null) { Log.Error("Couldn't create device enumerator."); return; }
            this.NotificationClientInst = new NotificationClient(this);

            if (this.PrintDeviceInfo) { PrintDeviceList(); }
        }

        // Selecting audio device
        IMMDevice? Device;
        bool? DeviceIsCapture = null; // null if we don't know because the device was specified by ID.
        int ErrorCode;

        if (this.DesiredDevice == "default")
        {
            Log.Info("Using default render device.");
            Device = GetDefaultDevice(this.DeviceEnumerator!, false);
            DeviceIsCapture = false;
            this.DeviceEnumerator!.RegisterEndpointNotificationCallback(this.NotificationClientInst);
        }
        else if (this.DesiredDevice == "defaultInput")
        {
            Log.Info("Using default capture device.");
            Device = GetDefaultDevice(this.DeviceEnumerator!, true);
            DeviceIsCapture = true;
            this.DeviceEnumerator!.RegisterEndpointNotificationCallback(this.NotificationClientInst);
        }
        else
        {
            ErrorCode = this.DeviceEnumerator!.GetDevice(this.DesiredDevice, out Device);
            if (IsError(ErrorCode) || Device == null)
            {
                Log.Warn("Given audio device does not exist on this system. Using default render device instead.");
                Device = GetDefaultDevice(this.DeviceEnumerator, false);
                DeviceIsCapture = false;
            }
            else
            {
                Log.Info("Using device specified in configuration.");
                ErrorCode = Device.GetState(out uint DeviceState);
                IsErrorAndOut(ErrorCode, "Failed to get status of device.");
                if (DeviceState == DEVICE_STATE_XXX.DEVICE_STATE_DISABLED) { Log.Error("The specified device is disabled."); return; } // TODO: Make it configurable what happens in these 3 cases.
                if (DeviceState == DEVICE_STATE_XXX.DEVICE_STATE_NOTPRESENT) { Log.Error("The specified device is known, but not currently present."); return; }
                if (DeviceState == DEVICE_STATE_XXX.DEVICE_STATE_UNPLUGGED) { Log.Error("The specified device is unplugged."); return; }
            }
        }

        if (Device == null) { Log.Error("Audio device is not valid!"); return; }

        if (DeviceIsCapture == null) // We don't know what type of device it is, find out.
        {
            IMMEndpoint Endpoint = (IMMEndpoint)Device; // equivalent to QueryInterface()
            if (Endpoint == null) { Log.Error("Couldn't get device endpoint.");  return; }
            
            ErrorCode = Endpoint.GetDataFlow(out EDataFlow DataFlow);
            if (IsErrorAndOut(ErrorCode, "Could not determine endpoint type.")) { return; }

            DeviceIsCapture = (DataFlow == EDataFlow.eCapture);
        }
        this.DeviceIsCapture = DeviceIsCapture.Value;

        // Get a client on the selected device, and query the system for current settings
        ErrorCode = Device.Activate(new Guid(AdditionalComIIDs.IAudioClient3IID), (uint)CLSCTX_ALL, IntPtr.Zero, out object ClientObj);
        if (IsErrorAndOut(ErrorCode, "Could not get audio client.")) { return; }
        this.Client = (IAudioClient3)ClientObj;
        
        ErrorCode = this.Client.GetDevicePeriod(out ulong DefaultInterval, out ulong MinimumExclusiveInterval);
        if (IsErrorAndOut(ErrorCode, "Could not get device timing info.")) { return; }

        ErrorCode = this.Client.GetCurrentSharedModeEnginePeriod(out IntPtr MixFormatPtr, out uint FramesPerBatch);
        if (IsErrorAndOut(ErrorCode, "Could not get current engine periodicity info.")) { return; }

        WaveFormatExtensible? FormatEx = WaveFormatExtensible.FromPointer(MixFormatPtr, out WaveFormatEx? Format);
        if (FormatEx != null) { this.MixFormat = (WaveFormatExtensible)FormatEx; }
        else if (Format != null)
        {
            Log.Warn("WASAPI returned a non-EXTENSIBLE mix format for some reason. Please report this to the ColorChord.NET developer.");
            WaveFormatEx BasicFormat = (WaveFormatEx)Format;
        }
        else { Log.Error("Mix format was null"); return; }

        Log.Info($"Default audio format is {this.MixFormat.Format} {WaveFormatGUIDs.GetNameFromGUID(this.MixFormat.SubFormat)}, {this.MixFormat.ChannelCount} channel, {this.MixFormat.SampleRate}Hz sample rate, {this.MixFormat.BitsPerSample}b per sample.");
        this.FormatIsPCM = (this.MixFormat.IsExtensible() && this.MixFormat.SubFormat == WaveFormatGUIDs.PCM) || (!this.MixFormat.IsExtensible() && this.MixFormat.Format == WaveFormatBasic.PCM);

        // Request PCM data directly
        WaveFormatExtensible RequestedFormat = new()
        {
            Format = WaveFormatBasic.Extensible,
            ChannelCount = this.MixFormat.ChannelCount,
            SampleRate = this.MixFormat.SampleRate,
            AvgBytesPerSec = this.MixFormat.ChannelCount * this.MixFormat.SampleRate * 2,
            BlockAlignment = (ushort)(this.MixFormat.ChannelCount * 2),
            BitsPerSample = 16,
            AppendedSize = 22,
            Samples = 16,
            ChannelMask = this.MixFormat.ChannelMask,
            SubFormat = WaveFormatGUIDs.PCM
        };

        IntPtr RequestedFormatPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf(RequestedFormat));
        Marshal.StructureToPtr(RequestedFormat, RequestedFormatPtr, false);
        int IsRequestSupportedRaw = this.Client.IsFormatSupported(AUDCLNT_SHAREMODE.AUDCLNT_SHAREMODE_SHARED, RequestedFormatPtr, out IntPtr ResponseFormatPtr);
        bool IsRequestSupported = !FORCE_DEFAULT_FORMAT && IsRequestSupportedRaw == 0;
        if (IsRequestSupported)
        {
            this.MixFormat = RequestedFormat;
            this.FormatIsPCM = true;
        }
        else
        {
            Marshal.FreeCoTaskMem(RequestedFormatPtr);
            RequestedFormatPtr = IntPtr.Zero;
            WaveFormatEx? ResponseFormat = WaveFormatEx.FromPointer(ResponseFormatPtr);

#pragma warning disable CS0162 // Unreachable code detected
            if (FORCE_DEFAULT_FORMAT) { Log.Warn("Requesting more optimal format from WASAPI was disabled at compile time."); }
            else { Log.Warn($"WASAPI responded with 0x{IsRequestSupportedRaw:X8} when PCM was requested, falling back to using its format instead."); }
#pragma warning restore CS0162 // Unreachable code detected

            if (( this.MixFormat.IsExtensible() && this.MixFormat.SubFormat == WaveFormatGUIDs.PCM) ||
                (!this.MixFormat.IsExtensible() && this.MixFormat.Format == WaveFormatBasic.PCM))
            {
                this.FormatIsPCM = true;
                if (this.MixFormat.BitsPerSample != 16) { Log.Error($"WASAPI format is {this.MixFormat.BitsPerSample}-bit PCM, which we don't support."); return; }
            }
            else if (( this.MixFormat.IsExtensible() && this.MixFormat.SubFormat == WaveFormatGUIDs.Float) ||
                     (!this.MixFormat.IsExtensible() && this.MixFormat.Format == WaveFormatBasic.Float))
            {
                this.FormatIsPCM = false;
                if (this.MixFormat.BitsPerSample != 32) { Log.Error($"WASAPI format is {this.MixFormat.BitsPerSample}-bit float, which we don't support."); return; }
            }
            else
            {
                Log.Error($"WASAPI format is {this.MixFormat.Format}, subformat {this.MixFormat.SubFormat}, which is neither PCM nor float, and hence is unsupported.");
                return;
            }
        }

        ErrorCode = this.Client.GetSharedModeEnginePeriod(IsRequestSupported ? RequestedFormatPtr : MixFormatPtr, out uint DefaultPeriodFrames, out uint FundamentalPeriodFrames, out uint MinimumPeriodFrames, out uint MaximumPeriodFrames);
        if (IsErrorAndOut(ErrorCode, "Could not get detailed engine periodicity info.")) { return; }
        Log.Debug($"WASAPI engine periodicities: default = {DefaultPeriodFrames}, fundamental = {FundamentalPeriodFrames}, min = {MinimumPeriodFrames}, max = {MaximumPeriodFrames} frames.");

        Log.Info($"Chosen audio format is {this.MixFormat.Format} {WaveFormatGUIDs.GetNameFromGUID(this.MixFormat.SubFormat)}, {this.MixFormat.ChannelCount} channel, {this.MixFormat.SampleRate}Hz sample rate, {this.MixFormat.BitsPerSample}b per sample.");
        Log.Info($"Default transaction period is {DefaultInterval} ticks, minimum for exclusive mode is {MinimumExclusiveInterval} ticks. Current mode is {FramesPerBatch} frames per dispatch.");

        Win32API.QueryPerformanceFrequency(out ulong TimerFrequency);
        this.BufferPeriodTimerTicks = FramesPerBatch * TimerFrequency / this.MixFormat.SampleRate;
        this.NoteFinder?.SetSampleRate((int)this.MixFormat.SampleRate);

        // Set up the stream
        uint StreamFlags = AUDCLNT_STREAMFLAGS_XXX.AUDCLNT_STREAMFLAGS_EVENTCALLBACK | 0x80000000; // 0x80000000 = AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM
        StreamFlags |= (this.DeviceIsCapture ? AUDCLNT_STREAMFLAGS_XXX.AUDCLNT_STREAMFLAGS_NOPERSIST : AUDCLNT_STREAMFLAGS_XXX.AUDCLNT_STREAMFLAGS_LOOPBACK);

        // TODO: Use InitializeSharedAudioStream instead of Initialize when using a microphone (doesn't work on loopback), this can reduce latency significantly! (e.g. 10ms -> 2.66ms)
        ErrorCode = this.Client.Initialize(AUDCLNT_SHAREMODE.AUDCLNT_SHAREMODE_SHARED, StreamFlags, DefaultInterval, 0, IsRequestSupported ? RequestedFormatPtr : MixFormatPtr);
        if (IsErrorAndOut(ErrorCode, "Could not init audio client.")) { return; }

        Marshal.FreeCoTaskMem(RequestedFormatPtr);
        RequestedFormatPtr = IntPtr.Zero;

        this.AudioEvent = new(false);
        this.AudioEventHandle = GCHandle.Alloc(this.AudioEvent);
        ErrorCode = this.Client.SetEventHandle(this.AudioEvent.SafeWaitHandle.DangerousGetHandle()); // DANGEROUS, OH NO
        if (IsErrorAndOut(ErrorCode, "Could not set audio client event handle.")) { return; }

        ErrorCode = this.Client.GetBufferSize(out uint BufferFrameCount);
        if (IsErrorAndOut(ErrorCode, "Could not get audio client buffer size.")) { return; }
        this.SystemBufferLength = BufferFrameCount;

        ErrorCode = this.Client.GetService(new Guid(ComIIDs.IAudioCaptureClientIID), out object CaptureClientObj);
        if (IsErrorAndOut(ErrorCode, "Could not get audio capture client.")) { return; }
        this.CaptureClient = (IAudioCaptureClient)CaptureClientObj;

        // Begin streaming
        ErrorCode = this.Client.Start();
        if (IsErrorAndOut(ErrorCode, "Could not start audio client.")) { return; }

        this.KeepGoing = true;
        this.ProcessThread = new Thread(ProcessEventAudio) { Name = $"WASAPILoopback {this.Name}" };
        this.ProcessThread.Start();
    }

    private static IMMDevice? GetDefaultDevice(IMMDeviceEnumerator enumerator, bool isCapture)
    {
        int ErrorCode = enumerator.GetDefaultAudioEndpoint(isCapture ? EDataFlow.eCapture : EDataFlow.eRender, ERole.eMultimedia, out IMMDevice Device);
        if (IsErrorAndOut(ErrorCode, "Failed to get default device.")) { return null; }
        return Device;
    }

    private void PrintDeviceList()
    {
        if (this.DeviceEnumerator == null) { Log.Error("Tried to print device list without a valid device enumerator."); return; }
        PrintDeviceList(this.DeviceEnumerator, EDataFlow.eRender);
        PrintDeviceList(this.DeviceEnumerator, EDataFlow.eCapture);
    }

    private static void PrintDeviceList(IMMDeviceEnumerator enumerator, EDataFlow dataFlow)
    {
        Log.Info((dataFlow == EDataFlow.eCapture ? "Capture" : "Render") + " Devices:");
        int ErrorCode = enumerator.EnumAudioEndpoints(dataFlow, DEVICE_STATE_XXX.DEVICE_STATE_ACTIVE, out IMMDeviceCollection Devices);
        if (IsErrorAndOut(ErrorCode, "Failed to get audio endpoints.")) { return; }

        ErrorCode = Devices.GetCount(out uint DeviceCount);
        if (IsErrorAndOut(ErrorCode, "Failed to get audio endpoint count.")) { return; }

        for(uint DeviceIndex = 0; DeviceIndex < DeviceCount; DeviceIndex++)
        {
            ErrorCode = Devices.Item(DeviceIndex, out IMMDevice Device);
            if (IsErrorAndOut(ErrorCode, "Failed to get audio device at " + DeviceIndex)) { continue; }

            ErrorCode = Device.GetId(out string DeviceID);
            if (IsErrorAndOut(ErrorCode, "Failed to get device ID at " + DeviceIndex)) { continue; }

            ErrorCode = Device.OpenPropertyStore(STGM.STGM_READ, out IPropertyStore Properties);
            if (IsErrorAndOut(ErrorCode, "Failed to get device properties at " + DeviceIndex)) { continue; }

            string DeviceFriendlyName = "[Name Retrieval Failed]";
            ErrorCode = Properties.GetCount(out uint PropertyCount);
            if (IsErrorAndOut(ErrorCode, "Failed to get device property count at " + DeviceIndex)) { continue; }

            for (uint PropIndex = 0; PropIndex < PropertyCount; PropIndex++)
            {
                ErrorCode = Properties.GetAt(PropIndex, out PROPERTYKEY Property);
                if (IsErrorAndOut(ErrorCode, "Failed to get device property at " + PropIndex)) { continue; }

                if (Property.fmtid == FriendlyNamePKEY && Property.pid == FriendlyNamePKEY_PID)
                {
                    ErrorCode = Properties.GetValue(ref Property, out PROPVARIANT Variant);
                    if (IsErrorAndOut(ErrorCode, "Failed to get device friendly name value.")) { continue; }

                    DeviceFriendlyName = Marshal.PtrToStringUni(Variant.Data.AsStringPtr) ?? "NULL";
                    break;
                }
            }

            Log.Info(string.Format("[{0}]: \"{1}\" = \"{2}\"", DeviceIndex, DeviceFriendlyName, DeviceID));
        }
    }

    public uint GetSampleRate() => this.MixFormat.SampleRate;

    public void Stop()
    {
        this.DeviceEnumerator?.UnregisterEndpointNotificationCallback(this.NotificationClientInst);
        this.KeepGoing = false;
        this.AudioEvent?.Set();
        this.ProcessThread?.Join();
        if (AudioEventHandle.IsAllocated) { AudioEventHandle.Free(); }
        this.AudioEvent?.Dispose();
        this.AudioEvent = null;
    }

    private unsafe void ProcessEventAudio()
    {
        int ErrorCode;
        while (this.KeepGoing)
        {
            this.AudioEvent!.WaitOne();
            if (!this.KeepGoing) { break; } // Early exit for when an event was used to break this loop
            if (this.CaptureClient == null) { Log.Warn("Capture client was not ready when an audio event was received."); continue; }
            if (this.NoteFinder == null) { Log.Warn("NoteFinder was not attached when an audio event was received."); continue; }

            while (this.CaptureClient.GetNextPacketSize(out uint PacketLength) >= 0 && PacketLength > 0)
            {
                ErrorCode = this.CaptureClient.GetBuffer(out IntPtr DataBuffer, out uint FramesAvailable, out AUDCLNT_BUFFERFLAGS BufferStatus, out ulong DevicePosition, out ulong CounterPosition);
                if (IsErrorAndOut(ErrorCode, "Failed to get audio buffer.")) { continue; }

                if (BufferStatus.HasFlag(AUDCLNT_BUFFERFLAGS.AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY)) { Log.Debug("WASAPI reported audio discontinuity"); }

                if (BufferStatus.HasFlag(AUDCLNT_BUFFERFLAGS.AUDCLNT_BUFFERFLAGS_SILENT))
                {
                    short[]? ProcessedData = this.NoteFinder.GetBufferToWrite(out int NFBufferRef);
                    if (ProcessedData == null) { goto SkipBuffer; }
                    Debug.Assert(FramesAvailable <= ProcessedData.Length); // TODO: Handle this properly (if needed?)
                    new Span<short>(ProcessedData, 0, (int)FramesAvailable).Clear(); // TODO: Can probably optimize this with the DFT to skip most processing
                    this.NoteFinder.FinishBufferWrite(NFBufferRef, FramesAvailable);
                    this.NoteFinder.InputDataEvent.Set();
                }
                else if (FramesAvailable > 0)
                {
                    int BytesPerSample = this.MixFormat.BitsPerSample / 8;
                    int ChannelCount = this.MixFormat.ChannelCount;
                    bool IsPCM = this.FormatIsPCM;

                    short[]? ProcessedData = this.NoteFinder.GetBufferToWrite(out int NFBufferRef);
                    if (ProcessedData == null) { goto SkipBuffer; }
                    Debug.Assert(FramesAvailable <= ProcessedData.Length); // TODO: Handle this properly (if needed?)

                    if (IsPCM && BytesPerSample == 2)
                    {
                        SampleConverter.ShortToShortMixdown(ChannelCount, FramesAvailable, (byte*)DataBuffer, ProcessedData);
                    }
                    else if (!IsPCM && BytesPerSample == 4)
                    {
                        SampleConverter.FloatToShortMixdown(ChannelCount, FramesAvailable, (byte*)DataBuffer, ProcessedData);
                    }
                    else { throw new InvalidDataException($"{nameof(WASAPILoopback)} cannot handle the current audio format: Channels={ChannelCount} BytesPerSample={BytesPerSample} IsPCM={IsPCM}"); }

                    this.NoteFinder.FinishBufferWrite(NFBufferRef, FramesAvailable);
                    this.NoteFinder.InputDataEvent.Set();
                }
                Win32API.QueryPerformanceCounter(out this.LastBufferArrivalTime);

                SkipBuffer:
                ErrorCode = this.CaptureClient.ReleaseBuffer(FramesAvailable);
                if (IsErrorAndOut(ErrorCode, "Failed to release audio buffer.")) { continue; }
            }
        }

        ErrorCode = this.Client == null ? -1 : this.Client.Stop();
        IsErrorAndOut(ErrorCode, "Failed to stop audio client.");
    }

    private static bool IsError(int hresult) => hresult < 0;

    private static bool IsErrorAndOut(int hresult, string output)
    {
        bool Error = IsError(hresult);
        if (Error) { Log.Error(output + " HRESULT: 0x" + hresult.ToString("X8")); }
        return Error;
    }

    protected void HandleDeviceChange()
    {
        Log.Info("WASAPI default device has changed, switching to new one.");
        lock (this.DeviceChangeLock)
        {
            Stop();
            Start(true);
        }
    }

    private sealed class NotificationClient(WASAPILoopback parent) : IMMNotificationClient
    {
        private readonly WASAPILoopback Parent = parent;

        public void OnDefaultDeviceChanged(EDataFlow dataFlow, ERole deviceRole, string defaultDeviceId)
        {
            if (deviceRole == ERole.eMultimedia && (dataFlow == EDataFlow.eAll || (dataFlow == EDataFlow.eRender && !this.Parent.DeviceIsCapture) || (dataFlow == EDataFlow.eCapture && this.Parent.DeviceIsCapture)))
            {
                Task.Run(this.Parent.HandleDeviceChange);
            }
        }

        public void OnDeviceAdded(string deviceId) { }
        public void OnDeviceRemoved(string deviceId) { }
        public void OnDeviceStateChanged(string deviceId, uint newState) { }
        public void OnPropertyValueChanged(string deviceId, PROPERTYKEY propertyKey) { }
    }
}
