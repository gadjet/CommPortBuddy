using System.Runtime.InteropServices;
using System.Text;

namespace ComPortBuddy.Services;

/// <summary>
/// Lightweight native Win32 serial session using kernel32 APIs directly.
/// Avoids pulsing DTR/RTS on open/close so ESP32/Arduino boards are not unexpectedly reset.
/// </summary>
public sealed class SerialPortSession : IDisposable
{
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint OPEN_EXISTING = 3;

    private const uint PURGE_TXABORT = 0x0001;
    private const uint PURGE_RXABORT = 0x0002;
    private const uint PURGE_TXCLEAR = 0x0004;
    private const uint PURGE_RXCLEAR = 0x0008;

    private const uint SETRTS = 3;
    private const uint CLRRTS = 4;
    private const uint SETDTR = 5;
    private const uint CLRDTR = 6;

    // DCB bitfield masks
    private const uint F_BINARY = 0x00000001;
    private const uint DTR_CONTROL_MASK = 0x00000030;
    private const uint DTR_CONTROL_DISABLE = 0x00000000;
    private const uint DTR_CONTROL_ENABLE = 0x00000010;
    private const uint RTS_CONTROL_MASK = 0x00003000;
    private const uint RTS_CONTROL_DISABLE = 0x00000000;
    private const uint RTS_CONTROL_ENABLE = 0x00001000;
    private const uint FLOW_FLAGS_CLEAR_MASK = ~(0x00000004u | 0x00000008u | 0x00000100u | 0x00000200u); // Clear OutxCtsFlow, OutxDsrFlow, OutX, InX

    private static readonly Lock ActivePortsLock = new();
    private static readonly HashSet<string> OwnedOpenPorts = new(StringComparer.OrdinalIgnoreCase);

    private readonly Lock _handleLock = new();
    private IntPtr _handle = new(-1);
    private CancellationTokenSource? _readCts;
    private Task? _readTask;

    public string PortName { get; }
    public int BaudRate { get; private set; }
    public bool DtrEnabled { get; private set; }
    public bool RtsEnabled { get; private set; }
    public bool IsOpen => _handle != new IntPtr(-1) && _handle != IntPtr.Zero;

    public event Action<string>? DataReceived;
    public event Action<string>? DisconnectedOnError;

    public static bool IsOpenedByComPortBuddy(string portName)
    {
        lock (ActivePortsLock)
        {
            return OwnedOpenPorts.Contains(portName);
        }
    }

    public SerialPortSession(string portName)
    {
        PortName = portName.Trim().ToUpperInvariant();
    }

    public bool TryOpen(int baudRate, bool enableDtr, bool enableRts, out string? errorMessage)
    {
        Close();

        IntPtr h = CreateFileW(
            @"\\.\" + PortName,
            GENERIC_READ | GENERIC_WRITE,
            dwShareMode: 0,
            lpSecurityAttributes: IntPtr.Zero,
            dwCreationDisposition: OPEN_EXISTING,
            dwFlagsAndAttributes: 0,
            hTemplateFile: IntPtr.Zero);

        if (h == new IntPtr(-1) || h == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            errorMessage = err switch
            {
                5 or 32 => $"{PortName} is currently in use by another application.",
                2 => $"{PortName} is disconnected.",
                _ => $"Could not open {PortName} (Win32 error {err})."
            };
            return false;
        }

        try
        {
            SetupComm(h, 16384, 4096);

            var dcb = new DCB { DCBlength = (uint)Marshal.SizeOf<DCB>() };
            if (!GetCommState(h, ref dcb))
            {
                int err = Marshal.GetLastWin32Error();
                CloseHandle(h);
                errorMessage = $"GetCommState failed (Win32 error {err}).";
                return false;
            }

            dcb.BaudRate = (uint)baudRate;
            dcb.ByteSize = 8;
            dcb.Parity = 0;   // NOPARITY
            dcb.StopBits = 0; // ONESTOPBIT

            // Configure binary mode, disable software/hardware flow control, and set exact DTR/RTS states cleanly
            uint flags = dcb.Flags;
            flags |= F_BINARY;
            flags &= FLOW_FLAGS_CLEAR_MASK;
            flags &= ~DTR_CONTROL_MASK;
            flags |= enableDtr ? DTR_CONTROL_ENABLE : DTR_CONTROL_DISABLE;
            flags &= ~RTS_CONTROL_MASK;
            flags |= enableRts ? RTS_CONTROL_ENABLE : RTS_CONTROL_DISABLE;
            dcb.Flags = flags;

            if (!SetCommState(h, ref dcb))
            {
                int err = Marshal.GetLastWin32Error();
                CloseHandle(h);
                errorMessage = $"SetCommState failed for {baudRate} baud (Win32 error {err}).";
                return false;
            }

            // Non-blocking short read timeout so ReadFile yields smoothly when closing
            var timeouts = new COMMTIMEOUTS
            {
                ReadIntervalTimeout = 15,
                ReadTotalTimeoutMultiplier = 0,
                ReadTotalTimeoutConstant = 45,
                WriteTotalTimeoutMultiplier = 10,
                WriteTotalTimeoutConstant = 250
            };
            if (!SetCommTimeouts(h, ref timeouts))
            {
                int err = Marshal.GetLastWin32Error();
                CloseHandle(h);
                errorMessage = $"SetCommTimeouts failed (Win32 error {err}).";
                return false;
            }

            PurgeComm(h, PURGE_RXCLEAR | PURGE_TXCLEAR);

            lock (_handleLock)
            {
                _handle = h;
                BaudRate = baudRate;
                DtrEnabled = enableDtr;
                RtsEnabled = enableRts;
            }

            lock (ActivePortsLock)
            {
                OwnedOpenPorts.Add(PortName);
            }

            // Capture the token now: Close() can null _readCts before the task starts
            var cts = new CancellationTokenSource();
            _readCts = cts;
            _readTask = Task.Run(() => ReadLoop(cts.Token));

            errorMessage = null;
            return true;
        }
        catch (Exception ex)
        {
            CloseHandle(h);
            errorMessage = ex.Message;
            return false;
        }
    }

    public void SetDtr(bool enabled)
    {
        lock (_handleLock)
        {
            if (!IsOpen) return;
            if (EscapeCommFunction(_handle, enabled ? SETDTR : CLRDTR))
                DtrEnabled = enabled;
        }
    }

    public void SetRts(bool enabled)
    {
        lock (_handleLock)
        {
            if (!IsOpen) return;
            if (EscapeCommFunction(_handle, enabled ? SETRTS : CLRRTS))
                RtsEnabled = enabled;
        }
    }

    /// <summary>
    /// Standard microcontroller reset pulse (keep DTR low, pulse RTS high for 100ms, then restore).
    /// Resets ESP32 / ESP8266 / Arduino auto-reset circuits into normal execution mode (not bootloader).
    /// </summary>
    public async Task PulseResetAsync()
    {
        bool prevDtr = DtrEnabled;
        bool prevRts = RtsEnabled;

        SetDtr(false);
        SetRts(true);
        await Task.Delay(100);
        SetRts(false);
        await Task.Delay(40);

        if (prevDtr) SetDtr(true);
        if (prevRts) SetRts(true);
    }

    public bool TryWrite(string text)
    {
        if (string.IsNullOrEmpty(text)) return true;
        byte[] bytes = Encoding.UTF8.GetBytes(text);

        lock (_handleLock)
        {
            if (!IsOpen) return false;
            // A write timeout returns success with fewer bytes written
            return WriteFile(_handle, bytes, (uint)bytes.Length, out uint written, IntPtr.Zero)
                   && written == bytes.Length;
        }
    }

    private void ReadLoop(CancellationToken token)
    {
        var buffer = new byte[4096];
        var decoder = Encoding.UTF8.GetDecoder();
        // Room for bytes carried over from a multi-byte character split across reads
        var charBuffer = new char[Encoding.UTF8.GetMaxCharCount(buffer.Length + 4)];

        while (!token.IsCancellationRequested)
        {
            IntPtr h;
            lock (_handleLock)
            {
                h = _handle;
            }

            if (h == new IntPtr(-1) || h == IntPtr.Zero)
                break;

            bool ok = ReadFile(h, buffer, (uint)buffer.Length, out uint bytesRead, IntPtr.Zero);
            if (!ok)
            {
                int err = Marshal.GetLastWin32Error();
                if (!token.IsCancellationRequested)
                {
                    CloseInternal(waitForReader: false);
                    DisconnectedOnError?.Invoke($"Device disconnected or port closed (error {err}).");
                }
                break;
            }

            if (bytesRead > 0)
            {
                int charsDecoded = decoder.GetChars(buffer, 0, (int)bytesRead, charBuffer, 0, flush: false);
                if (charsDecoded > 0)
                {
                    DataReceived?.Invoke(new string(charBuffer, 0, charsDecoded));
                }
            }
        }
    }

    public void Close() => CloseInternal(waitForReader: true);

    private void CloseInternal(bool waitForReader)
    {
        var cts = _readCts;
        _readCts = null;
        cts?.Cancel();

        IntPtr hToClose;
        lock (_handleLock)
        {
            hToClose = _handle;
            _handle = new IntPtr(-1);
        }

        bool hasHandle = hToClose != new IntPtr(-1) && hToClose != IntPtr.Zero;
        if (hasHandle)
        {
            PurgeComm(hToClose, PURGE_RXABORT | PURGE_TXABORT);
        }

        // Let the reader leave ReadFile before the handle is closed, so it never reads a closed (or reused) handle
        var task = _readTask;
        _readTask = null;
        if (waitForReader && task is not null && Task.CurrentId != task.Id)
        {
            try
            {
                task.Wait(500);
            }
            catch
            {
                // Ignore cancellation exceptions
            }
        }

        if (hasHandle)
        {
            CloseHandle(hToClose);
        }

        lock (ActivePortsLock)
        {
            OwnedOpenPorts.Remove(PortName);
        }

        cts?.Dispose();
    }

    public void Dispose() => Close();

    #region Win32 Interop

    [StructLayout(LayoutKind.Sequential)]
    private struct DCB
    {
        public uint DCBlength;
        public uint BaudRate;
        public uint Flags;
        public ushort wReserved;
        public ushort XonLim;
        public ushort XoffLim;
        public byte ByteSize;
        public byte Parity;
        public byte StopBits;
        public sbyte XonChar;
        public sbyte XoffChar;
        public sbyte ErrorChar;
        public sbyte EofChar;
        public sbyte EvtChar;
        public ushort wReserved1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct COMMTIMEOUTS
    {
        public uint ReadIntervalTimeout;
        public uint ReadTotalTimeoutMultiplier;
        public uint ReadTotalTimeoutConstant;
        public uint WriteTotalTimeoutMultiplier;
        public uint WriteTotalTimeoutConstant;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetupComm(IntPtr hFile, uint dwInQueue, uint dwOutQueue);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetCommState(IntPtr hFile, ref DCB lpDCB);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetCommState(IntPtr hFile, ref DCB lpDCB);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetCommTimeouts(IntPtr hFile, ref COMMTIMEOUTS lpCommTimeouts);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PurgeComm(IntPtr hFile, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool EscapeCommFunction(IntPtr hFile, uint dwFunc);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(
        IntPtr hFile,
        byte[] lpBuffer,
        uint nNumberOfBytesToRead,
        out uint lpNumberOfBytesRead,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(
        IntPtr hFile,
        byte[] lpBuffer,
        uint nNumberOfBytesToWrite,
        out uint lpNumberOfBytesWritten,
        IntPtr lpOverlapped);

    #endregion
}
