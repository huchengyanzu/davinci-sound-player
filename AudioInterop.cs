using System;
using System.IO;
using System.Runtime.InteropServices;

namespace DavinciMusic;

internal static class AudioNative
{
    internal const uint Mapper = 0xffffffff, Done = 1;
    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    internal struct WaveFormat
    {
        public ushort Tag, Channels;
        public uint SamplesPerSecond, AverageBytesPerSecond;
        public ushort BlockAlign, BitsPerSample, ExtraSize;
        public static WaveFormat Pcm(int rate, int channels, int bits = 16) => new()
        { Tag = 1, Channels = (ushort)channels, SamplesPerSecond = (uint)rate,
          BitsPerSample = (ushort)bits, BlockAlign = (ushort)(channels * bits / 8),
          AverageBytesPerSecond = (uint)(rate * channels * bits / 8) };
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct WaveHeader
    {
        public IntPtr Data;
        public uint BufferLength, BytesRecorded;
        public UIntPtr User;
        public uint Flags, Loops;
        public IntPtr Next;
        public UIntPtr Reserved;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct WaveInCaps
    {
        public ushort Manufacturer, Product;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        public uint Formats;
        public ushort Channels, Reserved;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct WaveOutCaps
    {
        public ushort Manufacturer, Product;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        public uint Formats;
        public ushort Channels, Reserved;
        public uint Support;
    }
    [StructLayout(LayoutKind.Explicit, Size = 12)]
    internal struct MultimediaTime { [FieldOffset(0)] public uint Type; [FieldOffset(4)] public uint Value; }
    [DllImport("winmm.dll")] internal static extern uint waveInGetNumDevs();
    [DllImport("winmm.dll")] internal static extern uint waveOutGetNumDevs();
    [DllImport("winmm.dll")] private static extern uint waveInMessage(IntPtr deviceId, uint message, IntPtr parameter1, UIntPtr parameter2);
    [DllImport("winmm.dll")] private static extern uint waveOutMessage(IntPtr deviceId, uint message, IntPtr parameter1, UIntPtr parameter2);
    internal static string? EndpointId(uint index, bool input)
    {
        IntPtr sizePointer = Marshal.AllocHGlobal(IntPtr.Size);
        try
        {
            Marshal.WriteIntPtr(sizePointer, IntPtr.Zero);
            uint result = input ? waveInMessage((IntPtr)index, 0x812, sizePointer, UIntPtr.Zero) : waveOutMessage((IntPtr)index, 0x812, sizePointer, UIntPtr.Zero);
            int size = Marshal.ReadInt32(sizePointer);
            if (result != 0 || size < 2 || size > 65536) return null;
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                result = input ? waveInMessage((IntPtr)index, 0x811, buffer, (UIntPtr)size) : waveOutMessage((IntPtr)index, 0x811, buffer, (UIntPtr)size);
                return result == 0 ? Marshal.PtrToStringUni(buffer) : null;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        finally { Marshal.FreeHGlobal(sizePointer); }
    }
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)] internal static extern uint waveInGetDevCapsW(UIntPtr id, out WaveInCaps caps, uint size);
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)] internal static extern uint waveOutGetDevCapsW(UIntPtr id, out WaveOutCaps caps, uint size);
    [DllImport("winmm.dll")] internal static extern uint waveInOpen(out IntPtr handle, uint id, ref WaveFormat format, IntPtr callback, IntPtr instance, uint flags);
    [DllImport("winmm.dll")] internal static extern uint waveOutOpen(out IntPtr handle, uint id, ref WaveFormat format, IntPtr callback, IntPtr instance, uint flags);
    [DllImport("winmm.dll")] internal static extern uint waveInPrepareHeader(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")] internal static extern uint waveInUnprepareHeader(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")] internal static extern uint waveInAddBuffer(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")] internal static extern uint waveInStart(IntPtr handle);
    [DllImport("winmm.dll")] internal static extern uint waveInReset(IntPtr handle);
    [DllImport("winmm.dll")] internal static extern uint waveInClose(IntPtr handle);
    [DllImport("winmm.dll")] internal static extern uint waveOutPrepareHeader(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")] internal static extern uint waveOutUnprepareHeader(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")] internal static extern uint waveOutWrite(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")] internal static extern uint waveOutReset(IntPtr handle);
    [DllImport("winmm.dll")] internal static extern uint waveOutClose(IntPtr handle);
    [DllImport("winmm.dll")] internal static extern uint waveOutPause(IntPtr handle);
    [DllImport("winmm.dll")] internal static extern uint waveOutRestart(IntPtr handle);
    [DllImport("winmm.dll")] internal static extern uint waveOutSetVolume(IntPtr handle, uint volume);
    [DllImport("winmm.dll")] internal static extern uint waveOutGetPosition(IntPtr handle, ref MultimediaTime time, uint size);
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)] private static extern uint waveOutGetErrorTextW(uint error, System.Text.StringBuilder text, uint size);
    internal static void Check(uint code, string action)
    {
        if (code == 0) return;
        var text = new System.Text.StringBuilder(256);
        waveOutGetErrorTextW(code, text, 256);
        throw new InvalidOperationException($"{action}失败：{text}（{code}）。请检查设备连接和 Windows 声音设置。");
    }
}

// Unmanaged storage remains allocated until reset/unprepare has returned the buffer to us.
internal sealed class AudioBuffer : IDisposable
{
    internal static readonly uint HeaderSize = (uint)Marshal.SizeOf<AudioNative.WaveHeader>();
    internal IntPtr Header { get; private set; }
    internal IntPtr Data { get; private set; }
    internal AudioNative.WaveHeader State => Marshal.PtrToStructure<AudioNative.WaveHeader>(Header);
    internal AudioBuffer(int length, byte[]? bytes = null)
    {
        Data = Marshal.AllocHGlobal(length);
        Header = Marshal.AllocHGlobal((int)HeaderSize);
        if (bytes != null) Marshal.Copy(bytes, 0, Data, length);
        Marshal.StructureToPtr(new AudioNative.WaveHeader { Data = Data, BufferLength = (uint)length }, Header, false);
    }
    public void Dispose()
    {
        if (Header != IntPtr.Zero) Marshal.FreeHGlobal(Header);
        if (Data != IntPtr.Zero) Marshal.FreeHGlobal(Data);
        Header = Data = IntPtr.Zero;
    }
}

// IMF interfaces are IUnknown interfaces (not IDispatch). These are their documented vtable slots.
// Keeping them here avoids bundling a COM interop runtime or third-party decoding DLLs.
internal sealed class AudioDecoder : IDisposable
{
    private const uint FirstAudio = 0xfffffffd, AllStreams = 0xfffffffe, MediaSource = 0xffffffff;
    private static readonly object StartupLock = new();
    private static bool _started;
    private IntPtr _reader;
    private bool _comInitialized;
    internal AudioNative.WaveFormat Format { get; private set; }
    internal double Duration { get; private set; }
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct Variant { [FieldOffset(0)] public ushort Type; [FieldOffset(8)] public long Value; }
    [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr reserved, uint flags);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref Variant variant);
    [DllImport("mfplat.dll")] private static extern int MFStartup(uint version, uint flags);
    [DllImport("mfplat.dll")] private static extern int MFCreateMediaType(out IntPtr mediaType);
    [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode)] private static extern int MFCreateSourceReaderFromURL(string url, IntPtr attributes, out IntPtr reader);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int StreamSelection(IntPtr self, uint stream, [MarshalAs(UnmanagedType.Bool)] bool selected);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CurrentType(IntPtr self, uint stream, out IntPtr type);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetType(IntPtr self, uint stream, IntPtr reserved, IntPtr type);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetGuid(IntPtr self, ref Guid key, ref Guid value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetUInt(IntPtr self, ref Guid key, uint value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetUInt(IntPtr self, ref Guid key, out uint value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetAttribute(IntPtr self, uint stream, ref Guid key, out Variant value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ReadSample(IntPtr self, uint stream, uint control, out uint actual, out uint flags, out long timestamp, out IntPtr sample);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetBuffer(IntPtr self, out IntPtr buffer);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int LockBuffer(IntPtr self, out IntPtr data, out uint max, out uint length);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int UnlockBuffer(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetPosition(IntPtr self, ref Guid format, ref Variant position);
    private static T Method<T>(IntPtr instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));
    private static void Hr(int value) { Marshal.ThrowExceptionForHR(value); }
    private static uint UInt(IntPtr type, string key)
    { var guid = new Guid(key); Hr(Method<GetUInt>(type, 7)(type, ref guid, out uint value)); return value; }

    internal AudioDecoder(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("音频文件不存在，请重新添加文件。", path);
        try
        {
            int com = CoInitializeEx(IntPtr.Zero, 0);
            _comInitialized = com >= 0;
            if (com < 0 && com != unchecked((int)0x80010106)) Hr(com);
            lock (StartupLock) { if (!_started) { Hr(MFStartup(0x20070, 0)); _started = true; } }
            Hr(MFCreateSourceReaderFromURL(Path.GetFullPath(path), IntPtr.Zero, out _reader));
            var durationKey = new Guid("6c990d33-bb8e-477a-8598-0d5d96fcd88a");
            int durationResult = Method<GetAttribute>(_reader, 12)(_reader, MediaSource, ref durationKey, out var duration);
            if (durationResult >= 0 && (duration.Type == 21 || duration.Type == 20)) Duration = Math.Max(0, duration.Value / 10000000d);
            PropVariantClear(ref duration);
            // Windows' FLAC handler may round MF_PD_DURATION down to whole seconds.
            // STREAMINFO carries the exact total samples without decoding the file.
            if (string.Equals(Path.GetExtension(path), ".flac", StringComparison.OrdinalIgnoreCase))
            {
                using var stream = File.OpenRead(path);
                Span<byte> header = stackalloc byte[26];
                if (stream.Read(header) == header.Length && header[0] == 'f' && header[1] == 'L' && header[2] == 'a' && header[3] == 'C' && (header[4] & 0x7f) == 0)
                {
                    ulong packed = 0;
                    for (int i = 18; i < 26; i++) packed = (packed << 8) | header[i];
                    uint sampleRate = (uint)(packed >> 44);
                    ulong samples = packed & 0xfffffffff;
                    if (sampleRate > 0 && samples > 0) Duration = samples / (double)sampleRate;
                }
            }
            Hr(Method<StreamSelection>(_reader, 4)(_reader, AllStreams, false));
            Hr(Method<StreamSelection>(_reader, 4)(_reader, FirstAudio, true));
            Hr(MFCreateMediaType(out var media));
            try
            {
                var majorKey = new Guid("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
                var audio = new Guid("73647561-0000-0010-8000-00aa00389b71");
                var subtypeKey = new Guid("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
                var pcm = new Guid("00000001-0000-0010-8000-00aa00389b71");
                Hr(Method<SetGuid>(media, 24)(media, ref majorKey, ref audio));
                Hr(Method<SetGuid>(media, 24)(media, ref subtypeKey, ref pcm));
                var bitsKey = new Guid("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
                Hr(Method<SetUInt>(media, 21)(media, ref bitsKey, 16));
                Hr(Method<SetType>(_reader, 7)(_reader, FirstAudio, IntPtr.Zero, media));
            }
            finally { Marshal.Release(media); }
            Hr(Method<CurrentType>(_reader, 6)(_reader, FirstAudio, out var current));
            try
            {
                int channels = (int)UInt(current, "37e48bf5-645e-4c5b-89de-ada9e29b696a");
                int rate = (int)UInt(current, "5faeeae7-0290-4c31-9e8a-c534f68d9dba");
                int bits = (int)UInt(current, "f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
                Format = AudioNative.WaveFormat.Pcm(rate, channels, bits);
            }
            finally { Marshal.Release(current); }
        }
        catch (Exception ex) { Dispose(); throw new InvalidOperationException($"无法读取音频“{Path.GetFileName(path)}”：文件可能损坏、受保护或缺少系统解码器。请尝试 MP3 或 PCM WAV 格式。{ex.Message}", ex); }
    }

    internal byte[]? Read()
    {
        // Source readers may return stream ticks without a sample; skip these until data or EOS.
        for (int ticks = 0; ticks < 1000; ticks++)
        {
            Hr(Method<ReadSample>(_reader, 9)(_reader, FirstAudio, 0, out _, out uint flags, out _, out var sample));
            try
            {
                if ((flags & 1) != 0) throw new InvalidOperationException("系统解码器报告音频读取失败，请检查文件是否完整。");
                if ((flags & 0x20) != 0) throw new InvalidOperationException("音频格式在播放中发生变化，请转换为 MP3 或 WAV 后重试。");
                if (sample == IntPtr.Zero) { if ((flags & 2) != 0) return null; continue; }
                Hr(Method<GetBuffer>(sample, 41)(sample, out var buffer));
                try
                {
                    Hr(Method<LockBuffer>(buffer, 3)(buffer, out var data, out _, out uint length));
                    try { var bytes = new byte[checked((int)length)]; Marshal.Copy(data, bytes, 0, bytes.Length); return bytes; }
                    finally { Hr(Method<UnlockBuffer>(buffer, 4)(buffer)); }
                }
                finally { Marshal.Release(buffer); }
            }
            finally { if (sample != IntPtr.Zero) Marshal.Release(sample); }
        }
        throw new InvalidOperationException("音频连续未返回有效数据，播放已停止。");
    }
    internal void Seek(double seconds)
    {
        Guid format = Guid.Empty;
        var position = new Variant { Type = 20, Value = (long)(Math.Max(0, seconds) * 10000000) };
        Hr(Method<SetPosition>(_reader, 8)(_reader, ref format, ref position));
    }
    public void Dispose()
    {
        if (_reader != IntPtr.Zero) { Marshal.Release(_reader); _reader = IntPtr.Zero; }
        if (_comInitialized) { CoUninitialize(); _comInitialized = false; }
    }
}
