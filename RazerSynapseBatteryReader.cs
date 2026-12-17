using System.Globalization;
using System.Text;
using System.Text.Json;

internal static class RazerSynapseBatteryReader
{
    // Razer Naga V2 Proで使われる製品IDとSynapseのログ保存先。
    private static readonly int[] NagaV2ProProductIds = { 0x00A7, 0x00A8 };
    private static readonly string LogDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Razer",
        "RazerAppEngine",
        "User Data",
        "Logs");

    // Synapseログを読み進め、最後に記録されたNaga V2 Proの残量を返す。
    public static async Task<int> ReadAsync(CancellationToken cancellationToken)
    {
        var logPath = FindLogPath();
        int? latestBatteryLevel = null;

        await using var stream = new FileStream(
            logPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

        while (await reader.ReadLineAsync() is { } line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!line.Contains("connectedDevices", StringComparison.Ordinal) ||
                !line.Contains("powerStatus", StringComparison.Ordinal))
            {
                continue;
            }

            if (TryParseBatteryRecord(line, out var batteryLevel))
            {
                latestBatteryLevel = batteryLevel;
            }
        }

        return latestBatteryLevel ??
            throw new InvalidOperationException("SynapseのログからRazer Naga V2 Proのバッテリー残量を取得できませんでした。");
    }

    // 現行のSynapse 4ログを優先し、別バージョンでは最新のbackground-managerログを探す。
    private static string FindLogPath()
    {
        var currentLog = Path.Combine(LogDirectory, "background-manager4.log");
        if (File.Exists(currentLog))
        {
            return currentLog;
        }

        if (Directory.Exists(LogDirectory))
        {
            var fallbackLog = Directory
                .EnumerateFiles(LogDirectory, "background-manager*.log")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (fallbackLog is not null)
            {
                return fallbackLog;
            }
        }

        throw new FileNotFoundException("Razer Synapseのbackground-managerログが見つかりません。", currentLog);
    }

    // ログ行のイベントJSONと、その中に文字列化された機器JSONを解析する。
    internal static bool TryParseBatteryRecord(string line, out int batteryLevel)
    {
        batteryLevel = 0;
        var jsonStart = line.IndexOf("{\"key\"", StringComparison.Ordinal);
        if (jsonStart < 0)
        {
            return false;
        }

        try
        {
            using var eventDocument = JsonDocument.Parse(line[jsonStart..]);
            var eventData = eventDocument.RootElement;
            if (!eventData.TryGetProperty("key", out var key) ||
                key.ValueKind != JsonValueKind.String ||
                key.GetString() != "connectedDevices" ||
                !eventData.TryGetProperty("newValue", out var newValue))
            {
                return false;
            }

            if (newValue.ValueKind == JsonValueKind.String)
            {
                var serializedDevice = newValue.GetString();
                if (string.IsNullOrEmpty(serializedDevice))
                {
                    return false;
                }

                using var deviceDocument = JsonDocument.Parse(serializedDevice);
                return TryGetBatteryLevel(deviceDocument.RootElement, out batteryLevel);
            }

            return TryGetBatteryLevel(newValue, out batteryLevel);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // 単体または配列の機器データから対象製品の残量を探して検証する。
    private static bool TryGetBatteryLevel(JsonElement deviceOrDevices, out int batteryLevel)
    {
        batteryLevel = 0;
        if (deviceOrDevices.ValueKind == JsonValueKind.Array)
        {
            foreach (var device in deviceOrDevices.EnumerateArray())
            {
                if (TryGetBatteryLevel(device, out batteryLevel))
                {
                    return true;
                }
            }

            return false;
        }

        if (deviceOrDevices.ValueKind != JsonValueKind.Object ||
            !deviceOrDevices.TryGetProperty("productId", out var productId) ||
            !productId.TryGetInt32(out var productIdValue) ||
            !NagaV2ProProductIds.Contains(productIdValue) ||
            !deviceOrDevices.TryGetProperty("powerStatus", out var powerStatus) ||
            powerStatus.ValueKind != JsonValueKind.Object ||
            !powerStatus.TryGetProperty("level", out var level))
        {
            return false;
        }

        if (level.ValueKind == JsonValueKind.Number)
        {
            return level.TryGetInt32(out batteryLevel) && IsValidBatteryLevel(batteryLevel);
        }

        if (level.ValueKind == JsonValueKind.String &&
            int.TryParse(level.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out batteryLevel))
        {
            return IsValidBatteryLevel(batteryLevel);
        }

        return false;
    }

    // 表示に使える0～100%の範囲か確認する。
    private static bool IsValidBatteryLevel(int batteryLevel) => batteryLevel is >= 0 and <= 100;
}
