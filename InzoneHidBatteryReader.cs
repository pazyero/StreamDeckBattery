using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Threading;

internal static class InzoneHidBatteryReader
{
    private static readonly Guid HidClassGuid = GetHidClassGuid();
    private static int _sequence;

    // ドングルへ残量問い合わせを送り、制限時間内に受信した応答から左右とケースの値を返す。
    public static async Task<BatterySnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        using var device = OpenInzoneBudsDevice();
        var sequence = unchecked((byte)Interlocked.Increment(ref _sequence));
        var report = CreateBatteryRequest(sequence);

        await using var stream = new FileStream(device, FileAccess.ReadWrite, 64, isAsync: true);
        await stream.WriteAsync(report.AsMemory(), cancellationToken);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var input = new byte[64];

        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(input.AsMemory(), timeout.Token);
                if (read < 20 || input[0] != 0x02)
                {
                    continue;
                }

                if (TryParseBatteryReport(input.AsSpan(0, read), sequence, out var snapshot) ||
                    TryParseBatteryReport(input.AsSpan(0, read), null, out snapshot))
                {
                    return snapshot;
                }
            }
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("INZONE Budsからバッテリー応答がありません。イヤホンをケースから取り出し、USBドングルの接続を確認してください。", ex);
        }
    }

    // 機器の通信仕様に沿って、シーケンス番号とチェックサム付きの問い合わせレポートを作る。
    internal static byte[] CreateBatteryRequest(byte sequence)
    {
        var packet = new byte[12];
        packet[0] = 0x01;
        packet[1] = 0x00;
        packet[2] = 0xFC;
        packet[3] = 0x08;
        packet[4] = 0x96;
        packet[5] = 0xC3;
        packet[6] = 0x41;
        packet[7] = 0x04;
        packet[8] = 0x01;
        packet[9] = sequence;
        packet[10] = 0x00;
        packet[11] = CalculateChecksum(packet.AsSpan(4, 7));

        var report = new byte[64];
        report[0] = 0x02;
        report[1] = (byte)packet.Length;
        packet.CopyTo(report, 2);
        return report;
    }

    // 受信レポートの識別子を確認し、左右イヤホンとケースの残量を取り出す。
    internal static bool TryParseBatteryReport(ReadOnlySpan<byte> report, byte? sequence, out BatterySnapshot snapshot)
    {
        snapshot = new BatterySnapshot(null, null, null);
        if (report.Length < 0x13 ||
            report[0] != 0x02 ||
            report[1] < 0x12 ||
            report[8] != 0x14 ||
            report[9] != 0x04 ||
            report[10] != 0x10 ||
            (sequence.HasValue && report[11] != sequence.Value))
        {
            return false;
        }

        snapshot = new BatterySnapshot(
            ParsePercentage(report[0x0E]),
            ParsePercentage(report[0x10]),
            ParsePercentage(report[0x12]));
        return true;
    }

    // バイト値がパーセンテージの範囲内にある場合だけ残量として扱う。
    private static int? ParsePercentage(byte value) => value <= 100 ? value : null;

    // チェックサム対象範囲の各バイトを加算し、下位8ビットを返す。
    private static byte CalculateChecksum(ReadOnlySpan<byte> bytes)
    {
        var sum = 0;
        foreach (var value in bytes)
        {
            sum += value;
        }
        return (byte)sum;
    }

    // 接続中のHID機器を列挙し、INZONE Budsの制御用インターフェースを開く。
    private static SafeFileHandle OpenInzoneBudsDevice()
    {
        var hidClassGuid = HidClassGuid;
        var deviceInfoSet = SetupDiGetClassDevs(ref hidClassGuid, null, IntPtr.Zero, DigcfPresent | DigcfDeviceInterface);
        if (deviceInfoSet == InvalidHandle)
        {
            throw new InvalidOperationException($"HIDデバイスを列挙できません: {Marshal.GetLastWin32Error()}");
        }

        try
        {
            for (uint index = 0; ; index++)
            {
                var interfaceData = new DeviceInterfaceData
                {
                    Size = Marshal.SizeOf<DeviceInterfaceData>()
                };
                if (!SetupDiEnumDeviceInterfaces(deviceInfoSet, IntPtr.Zero, ref hidClassGuid, index, ref interfaceData))
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error == ErrorNoMoreItems)
                    {
                        break;
                    }
                    throw new InvalidOperationException($"HIDインターフェースを列挙できません: {error}");
                }

                var requiredSize = 0;
                _ = SetupDiGetDeviceInterfaceDetail(deviceInfoSet, ref interfaceData, IntPtr.Zero, 0, out requiredSize, IntPtr.Zero);
                if (requiredSize < 6)
                {
                    continue;
                }
                var detailBuffer = Marshal.AllocHGlobal(requiredSize);
                try
                {
                    Marshal.WriteInt32(detailBuffer, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetail(deviceInfoSet, ref interfaceData, detailBuffer, requiredSize, out _, IntPtr.Zero))
                    {
                        continue;
                    }

                    var path = Marshal.PtrToStringUni(IntPtr.Add(detailBuffer, 4));
                    if (string.IsNullOrEmpty(path))
                    {
                        continue;
                    }

                    var handle = CreateFile(path, GenericRead | GenericWrite, FileShareRead | FileShareWrite,
                        IntPtr.Zero, OpenExisting, FileFlagOverlapped, IntPtr.Zero);
                    if (handle.IsInvalid)
                    {
                        handle.Dispose();
                        continue;
                    }

                    if (IsInzoneBudsControlCollection(handle))
                    {
                        return handle;
                    }
                    handle.Dispose();
                }
                finally
                {
                    Marshal.FreeHGlobal(detailBuffer);
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(deviceInfoSet);
        }

        throw new InvalidOperationException("INZONE Budsの制御インターフェースが見つかりません。USBドングルを接続し、イヤホンをケースから取り出してください。");
    }

    // VID/PIDとHIDコレクション情報を確認し、対象の制御インターフェースか判定する。
    private static bool IsInzoneBudsControlCollection(SafeFileHandle handle)
    {
        var attributes = new HidAttributes { Size = Marshal.SizeOf<HidAttributes>() };
        if (!HidD_GetAttributes(handle, ref attributes) || attributes.VendorId != 0x054C || attributes.ProductId != 0x0EC2)
        {
            return false;
        }

        if (!HidD_GetPreparsedData(handle, out var preparsedData))
        {
            return false;
        }
        try
        {
            var caps = new HidpCaps { Reserved = new ushort[17] };
            return HidP_GetCaps(preparsedData, ref caps) == HidpStatusSuccess &&
                   caps.UsagePage == 0xFF04 &&
                   caps.Usage == 0x0001 &&
                   caps.InputReportByteLength >= 64 &&
                   caps.OutputReportByteLength >= 64;
        }
        finally
        {
            _ = HidD_FreePreparsedData(preparsedData);
        }
    }

    // Windows HIDクラスのGUIDを取得し、機器列挙に利用する。
    private static Guid GetHidClassGuid()
    {
        HidD_GetHidGuid(out var guid);
        return guid;
    }

    private const uint DigcfPresent = 0x00000002;
    private const uint DigcfDeviceInterface = 0x00000010;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;
    private const uint FileFlagOverlapped = 0x40000000;
    private const int ErrorNoMoreItems = 259;
    private const int HidpStatusSuccess = 0x00110000;
    private static readonly IntPtr InvalidHandle = new(-1);

    // SetupAPIとHID APIへ渡すWindowsネイティブ構造体および関数宣言。
    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInterfaceData
    {
        public int Size;
        public Guid InterfaceClassGuid;
        public int Flags;
        public UIntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HidAttributes
    {
        public int Size;
        public ushort VendorId;
        public ushort ProductId;
        public ushort VersionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HidpCaps
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
        public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    [DllImport("hid.dll")]
    private static extern void HidD_GetHidGuid(out Guid hidGuid);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetAttributes(SafeFileHandle hidDeviceObject, ref HidAttributes attributes);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetPreparsedData(SafeFileHandle hidDeviceObject, out IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_FreePreparsedData(IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern int HidP_GetCaps(IntPtr preparsedData, ref HidpCaps capabilities);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid, uint memberIndex, ref DeviceInterfaceData deviceInterfaceData);

    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetDeviceInterfaceDetailW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr deviceInfoSet, ref DeviceInterfaceData deviceInterfaceData, IntPtr detailData, int detailDataSize, out int requiredSize, IntPtr deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);
}
