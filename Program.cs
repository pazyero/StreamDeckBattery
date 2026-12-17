using System.Text;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.ComponentModel;
using System.Windows.Forms;

internal static class Program
{
    private const string ActionUuid = "com.teccu.batterydeck.inzone-battery";
    private const int TargetHardwareAndSoftware = 0;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    // Stream Deckへ接続情報を登録し、イベントを受け取るプラグイン本体を起動する。
    private static async Task<int> Main(string[] args)
    {
        var options = ParseArguments(args);
        if (options.Port <= 0 || string.IsNullOrWhiteSpace(options.PluginUuid))
        {
            Console.Error.WriteLine("Stream Deckから渡された接続情報が不足しています。");
            return 1;
        }

        using var socket = new ClientWebSocket();
        using var shutdown = new CancellationTokenSource();
        try
        {
            await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{options.Port}"), shutdown.Token);
            await SendAsync(socket, new { @event = options.RegisterEvent, uuid = options.PluginUuid }, shutdown.Token);
            var client = new StreamDeckClient(socket, options.PluginUuid);
            await client.RunAsync(shutdown.Token);
            return 0;
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
        {
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"プラグインを開始できませんでした: {ex}");
            return 1;
        }
    }

    // Stream Deckの起動引数からWebSocket接続に必要な値を読み取る。
    private static LaunchOptions ParseArguments(string[] args)
    {
        var options = new LaunchOptions();
        for (var i = 0; i + 1 < args.Length; i += 2)
        {
            switch (args[i])
            {
                case "-port":
                    if (int.TryParse(args[i + 1], out var port))
                    {
                        options.Port = port;
                    }
                    break;
                case "-pluginUUID":
                    options.PluginUuid = args[i + 1];
                    break;
                case "-registerEvent":
                    options.RegisterEvent = args[i + 1];
                    break;
            }
        }
        return options;
    }

    // Stream DeckプロトコルのメッセージをJSON形式で送信する。
    internal static async Task SendAsync(ClientWebSocket socket, object message, CancellationToken cancellationToken)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
        await socket.SendAsync(new ArraySegment<byte>(data), WebSocketMessageType.Text, true, cancellationToken);
    }

    private sealed class LaunchOptions
    {
        public int Port { get; set; }
        public string PluginUuid { get; set; } = "";
        public string RegisterEvent { get; set; } = "registerPlugin";
    }

    // Stream Deckとの通信、各アクションの設定、バッテリー表示をまとめて管理する。
    private sealed class StreamDeckClient
    {
        private const string BatteryActionUuid = "com.teccu.batterydeck.inzone-battery";
        private readonly ClientWebSocket _socket;
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private readonly SemaphoreSlim _readLock = new(1, 1);
        private readonly SemaphoreSlim _batteryLock = new(1, 1);
        private readonly SemaphoreSlim _iconPickerLock = new(1, 1);
        private readonly ConcurrentDictionary<string, ActionSettings> _actions = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, DeviceBatteryResult> _batteryResults = new(StringComparer.Ordinal);
        private readonly CancellationTokenSource _stop = new();
        private readonly string _pluginUuid;
        private static readonly string DefaultImage = "data:image/svg+xml;base64," + Convert.ToBase64String(
            Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"144\" height=\"144\" viewBox=\"0 0 144 144\"><rect x=\"28\" y=\"46\" width=\"82\" height=\"52\" rx=\"8\" fill=\"none\" stroke=\"#d8dee9\" stroke-width=\"8\"/><rect x=\"110\" y=\"61\" width=\"9\" height=\"22\" rx=\"3\" fill=\"#d8dee9\"/><path d=\"M66 54 52 75h14l-5 17 20-25H67z\" fill=\"#d8dee9\"/></svg>"));

        public StreamDeckClient(ClientWebSocket socket, string pluginUuid)
        {
            _socket = socket;
            _pluginUuid = pluginUuid;
        }

        // イベント受信と定期更新を並行して実行し、終了時に更新処理も停止する。
        public async Task RunAsync(CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
            var pollTask = PollBatteryAsync(linked.Token);
            try
            {
                while (_socket.State == WebSocketState.Open && !linked.IsCancellationRequested)
                {
                    var json = await ReceiveMessageAsync(linked.Token);
                    if (json is null)
                    {
                        break;
                    }

                    await HandleMessageAsync(json.Value, linked.Token);
                }
            }
            finally
            {
                _stop.Cancel();
                try { await pollTask; } catch (OperationCanceledException) { }
            }
        }

        // アクションの表示・設定変更・キー押下など、Stream Deckからのイベントを処理する。
        private async Task HandleMessageAsync(JsonElement message, CancellationToken cancellationToken)
        {
            var eventName = message.TryGetProperty("event", out var eventValue) ? eventValue.GetString() : null;
            var context = message.TryGetProperty("context", out var contextValue) ? contextValue.GetString() : null;
            if (string.IsNullOrEmpty(eventName))
            {
                return;
            }

            switch (eventName)
            {
                case "willAppear" when !string.IsNullOrEmpty(context):
                    if (!_actions.ContainsKey(context))
                    {
                        _actions[context] = new ActionSettings();
                    }
                    ReadSettings(context, message);
                    await RefreshSettingsAsync(context, cancellationToken);
                    await RefreshBatteryAsync(_actions[context].Device, cancellationToken);
                    break;
                case "willDisappear" when !string.IsNullOrEmpty(context):
                    _actions.TryRemove(context, out _);
                    break;
                case "didReceiveSettings" when !string.IsNullOrEmpty(context):
                    var previousSettingsDevice = _actions.TryGetValue(context, out var previousSettings)
                        ? previousSettings.Device
                        : null;
                    ReadSettings(context, message);
                    if (_actions.TryGetValue(context, out var updatedSettings))
                    {
                        if (previousSettingsDevice != updatedSettings.Device || !_batteryResults.ContainsKey(updatedSettings.Device))
                        {
                            await RefreshBatteryAsync(updatedSettings.Device, cancellationToken);
                        }
                        else
                        {
                            await RenderAsync(context, cancellationToken);
                        }
                    }
                    break;
                case "keyDown" when !string.IsNullOrEmpty(context):
                    if (_actions.TryGetValue(context, out var actionSettings))
                    {
                        await RunConfiguredCommandAsync(context, actionSettings.Command, cancellationToken);
                        await RefreshBatteryAsync(actionSettings.Device, cancellationToken);
                    }
                    break;
                case "sendToPlugin":
                    var targetContext = message.TryGetProperty("targetContext", out var targetContextValue) &&
                                        targetContextValue.ValueKind == JsonValueKind.String
                        ? targetContextValue.GetString()
                        : null;
                    if (string.IsNullOrWhiteSpace(targetContext) &&
                        !string.Equals(context, _pluginUuid, StringComparison.Ordinal))
                    {
                        targetContext = context;
                    }
                    if (string.IsNullOrWhiteSpace(targetContext))
                    {
                        Console.Error.WriteLine($"設定更新を適用できません。対象コンテキストを特定できません。context={context ?? "(なし)"}");
                        break;
                    }

                    if (message.TryGetProperty("payload", out var pluginPayload) &&
                        pluginPayload.ValueKind == JsonValueKind.Object)
                    {
                        if ((pluginPayload.TryGetProperty("iconPicker", out var iconPicker) ||
                             pluginPayload.TryGetProperty("iconImport", out iconPicker)) &&
                            iconPicker.ValueKind == JsonValueKind.Object)
                        {
                            await ImportIconAsync(targetContext, iconPicker, cancellationToken);
                            break;
                        }

                        if (!pluginPayload.TryGetProperty("settings", out var settings) ||
                            settings.ValueKind != JsonValueKind.Object)
                        {
                            Console.Error.WriteLine("プロパティインスペクターから設定を受信できませんでした: payload.settingsがありません。");
                            break;
                        }

                        var previousPluginSettingsDevice = _actions.TryGetValue(targetContext, out var previousPluginSettings)
                            ? previousPluginSettings.Device
                            : null;
                        _actions[targetContext] = ActionSettings.FromJson(settings);
                        await SendAsync(new
                        {
                            @event = "setSettings",
                            context = _pluginUuid,
                            action = BatteryActionUuid,
                            targetContext,
                            payload = settings
                        }, cancellationToken);
                        if (previousPluginSettingsDevice != _actions[targetContext].Device || !_batteryResults.ContainsKey(_actions[targetContext].Device))
                        {
                            await RefreshBatteryAsync(_actions[targetContext].Device, cancellationToken);
                        }
                        else
                        {
                            await RenderAsync(targetContext, cancellationToken);
                        }
                    }
                    else
                    {
                        Console.Error.WriteLine("プロパティインスペクターから設定を受信できませんでした: payloadがありません。");
                    }
                    break;
            }
        }

        // アイコン選択要求を処理し、変換結果またはエラーをプロパティインスペクターへ返す。
        private async Task ImportIconAsync(string targetContext, JsonElement request, CancellationToken cancellationToken)
        {
            var requestId = request.TryGetProperty("requestId", out var requestIdValue) &&
                            requestIdValue.ValueKind == JsonValueKind.String
                ? requestIdValue.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(requestId))
            {
                Console.Error.WriteLine("アイコン読み込み要求にrequestIdがありません。");
                return;
            }

            string? image = null;
            string? error = null;
            var canceled = false;
            try
            {
                var path = request.TryGetProperty("path", out var pathValue) &&
                           pathValue.ValueKind == JsonValueKind.String
                    ? pathValue.GetString()
                    : await SelectIconFileAsync(cancellationToken);
                if (path is null)
                {
                    canceled = true;
                }
                else
                {
                    image = ConvertIconFile(path);
                }
            }
            catch (Exception ex) when (
                ex is IOException or UnauthorizedAccessException or ArgumentException or
                ExternalException or OutOfMemoryException or NotSupportedException or
                InvalidOperationException or ThreadStateException)
            {
                Console.Error.WriteLine($"選択されたアイコンを読み込めません: {ex.Message}");
                error = ex switch
                {
                    FileNotFoundException or DirectoryNotFoundException => "選択した画像ファイルが見つかりません。",
                    UnauthorizedAccessException => "選択した画像ファイルへのアクセスが拒否されました。",
                    NotSupportedException => "PNG、JPEG、BMP、GIF形式の画像を選択してください。",
                    InvalidOperationException or Win32Exception or ThreadStateException => "Windowsの画像選択ダイアログを開けませんでした。",
                    _ => "選択した画像を読み込めません。ファイル形式や破損がないか確認してください。"
                };
            }

            await SendAsync(new
            {
                @event = "sendToPropertyInspector",
                context = targetContext,
                action = BatteryActionUuid,
                payload = new { requestId, image, error, canceled }
            }, cancellationToken);
        }

        // Windowsのファイル選択ダイアログをSTAスレッドで開き、選択されたパスを返す。
        private async Task<string?> SelectIconFileAsync(CancellationToken cancellationToken)
        {
            await _iconPickerLock.WaitAsync(cancellationToken);
            try
            {
                var completion = new TaskCompletionSource<string?>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var thread = new Thread(() =>
                {
                    try
                    {
                        using var dialog = new OpenFileDialog
                        {
                            Title = "Battery Deck アイコンを選択",
                            Filter = "画像ファイル (*.png;*.jpg;*.jpeg;*.bmp;*.gif)|*.png;*.jpg;*.jpeg;*.bmp;*.gif|すべてのファイル (*.*)|*.*",
                            CheckFileExists = true,
                            Multiselect = false
                        };
                        completion.TrySetResult(
                            dialog.ShowDialog() == DialogResult.OK ? dialog.FileName : null);
                    }
                    catch (Exception ex) when (
                        ex is InvalidOperationException or Win32Exception or ThreadStateException)
                    {
                        completion.TrySetException(ex);
                    }
                })
                {
                    IsBackground = true
                };
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
                return await completion.Task.WaitAsync(cancellationToken);
            }
            finally
            {
                _iconPickerLock.Release();
            }
        }

        // 画像を検証して144x144のPNGへ変換し、保存可能なdata URLにする。
        private static string ConvertIconFile(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            {
                throw new ArgumentException("画像の絶対パスが指定されていません。");
            }

            var file = new FileInfo(path);
            if (!file.Exists)
            {
                throw new FileNotFoundException("画像ファイルが見つかりません。", path);
            }
            if (file.Length == 0 || file.Length > 10 * 1024 * 1024)
            {
                throw new InvalidDataException("画像ファイルは空、または10MBを超えています。");
            }

            var extension = Path.GetExtension(path);
            if (!new[] { ".png", ".jpg", ".jpeg", ".bmp", ".gif" }
                .Contains(extension, StringComparer.OrdinalIgnoreCase))
            {
                throw new NotSupportedException("対応していない画像形式です。");
            }

            using var source = Image.FromFile(path);
            if (source.Width <= 0 || source.Height <= 0 || source.Width > 16384 || source.Height > 16384)
            {
                throw new InvalidDataException("画像サイズが対応範囲外です。");
            }

            var scale = Math.Min(144d / source.Width, 144d / source.Height);
            var width = Math.Max(1, (int)Math.Round(source.Width * scale));
            var height = Math.Max(1, (int)Math.Round(source.Height * scale));
            using var bitmap = new Bitmap(144, 144, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.Clear(Color.Transparent);
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                graphics.DrawImage(source, (144 - width) / 2, (144 - height) / 2, width, height);
            }

            using var stream = new MemoryStream();
            bitmap.Save(stream, ImageFormat.Png);
            return "data:image/png;base64," + Convert.ToBase64String(stream.ToArray());
        }

        // Stream Deckにアクション設定の再送を要求する。
        private async Task RefreshSettingsAsync(string context, CancellationToken cancellationToken)
        {
            await SendAsync(new { @event = "getSettings", context }, cancellationToken);
        }

        // Stream Deckから届いた設定をアクションごとのメモリ状態に読み込む。
        private void ReadSettings(string context, JsonElement message)
        {
            if (message.TryGetProperty("payload", out var payload) &&
                payload.TryGetProperty("settings", out var settings))
            {
                _actions[context] = ActionSettings.FromJson(settings);
            }
        }

        // 表示中のアクションで使われているデバイスの残量を30秒ごとに更新する。
        private async Task PollBatteryAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (_actions.Count > 0)
                {
                    var devices = _actions.Values.Select(settings => settings.Device).Distinct(StringComparer.Ordinal).ToArray();
                    foreach (var device in devices)
                    {
                        await RefreshBatteryAsync(device, cancellationToken);
                    }
                }

                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            }
        }

        // デバイスから残量を取得し、対象アクションを再描画する。取得失敗もログと表示へ反映する。
        private async Task RefreshBatteryAsync(string device, CancellationToken cancellationToken)
        {
            await _batteryLock.WaitAsync(cancellationToken);
            try
            {
                var result = device switch
                {
                    "razer" => new DeviceBatteryResult(await RazerSynapseBatteryReader.ReadAsync(cancellationToken), null),
                    _ => new DeviceBatteryResult(null, await InzoneHidBatteryReader.ReadAsync(cancellationToken))
                };
                _batteryResults[device] = result;
                foreach (var pair in _actions.ToArray())
                {
                    if (pair.Value.Device == device)
                    {
                        await RenderAsync(pair.Key, cancellationToken);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"{DeviceName(device)}の残量を取得できません: {ex.Message}");
                _batteryResults[device] = new DeviceBatteryResult(null, null);
                foreach (var pair in _actions.ToArray())
                {
                    if (pair.Value.Device == device)
                    {
                        await RenderAsync(pair.Key, cancellationToken);
                    }
                }
            }
            finally
            {
                _batteryLock.Release();
            }
        }

        // 残量に合うアイコンとタイトルを選び、Stream Deckのキーへ表示する。
        private async Task RenderAsync(string context, CancellationToken cancellationToken)
        {
            if (!_actions.TryGetValue(context, out var settings) ||
                !_batteryResults.TryGetValue(settings.Device, out var result))
            {
                return;
            }

            var percentage = settings.Device == "razer"
                ? result.Single
                : result.Inzone is null ? null : settings.Select(result.Inzone);
            var icon = percentage.HasValue ? settings.IconFor(percentage.Value) : null;
            await SendAsync(new
            {
                @event = "setImage",
                context,
                payload = new
                {
                    image = string.IsNullOrEmpty(icon) ? DefaultImage : icon,
                    target = TargetHardwareAndSoftware
                }
            }, cancellationToken);
            await SendAsync(new
            {
                @event = "setTitle",
                context,
                payload = new
                {
                    title = percentage.HasValue ? $"{percentage.Value}%" : "--",
                    target = TargetHardwareAndSoftware
                }
            }, cancellationToken);
        }

        // デバイス識別子をログ表示用の名前に変換する。
        private static string DeviceName(string device) => device == "razer" ? "Razer Naga V2 Pro" : "INZONE Buds";

        // キー押下時に設定コマンドを実行する。shell:形式はExplorer、それ以外はcmd.exeへ渡す。
        private async Task RunConfiguredCommandAsync(
            string context,
            string command,
            CancellationToken cancellationToken)
        {
            var configuredCommand = command.Trim();
            if (configuredCommand.Length == 0)
            {
                return;
            }

            try
            {
                if (configuredCommand.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
                {
                    var shellProcess = Process.Start(new ProcessStartInfo("explorer.exe", configuredCommand)
                    {
                        UseShellExecute = true
                    });
                    if (shellProcess is null)
                    {
                        throw new InvalidOperationException("Explorerのプロセスを起動できませんでした。");
                    }

                    shellProcess.Dispose();
                    Console.Error.WriteLine("設定されたshell:コマンドをExplorerで開きました。");
                    return;
                }

                var commandProcessor = Environment.GetEnvironmentVariable("ComSpec");
                if (string.IsNullOrWhiteSpace(commandProcessor))
                {
                    commandProcessor = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                }

                var startInfo = new ProcessStartInfo(commandProcessor)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
                };
                startInfo.ArgumentList.Add("/d");
                startInfo.ArgumentList.Add("/s");
                startInfo.ArgumentList.Add("/c");
                startInfo.ArgumentList.Add(configuredCommand);
                var process = Process.Start(startInfo);
                if (process is null)
                {
                    throw new InvalidOperationException("cmd.exeのプロセスを起動できませんでした。");
                }

                Console.Error.WriteLine("設定されたcmdを起動しました。");
                _ = ObserveCommandExitAsync(process, context);
            }
            catch (Exception ex) when (
                ex is Win32Exception or InvalidOperationException or ArgumentException)
            {
                Console.Error.WriteLine($"設定されたcmdを起動できません: {ex.Message}");
                await ShowActionAlertAsync(context, cancellationToken);
            }
        }

        // 起動したcmd.exeの終了を待ち、異常終了した場合はキーに警告を表示する。
        private async Task ObserveCommandExitAsync(Process process, string context)
        {
            using (process)
            {
                try
                {
                    await process.WaitForExitAsync(_stop.Token);
                    if (process.ExitCode != 0)
                    {
                        Console.Error.WriteLine($"設定されたcmdが終了コード {process.ExitCode} で終了しました。");
                        await ShowActionAlertAsync(context, _stop.Token);
                    }
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                {
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                {
                    Console.Error.WriteLine($"設定されたcmdの終了状態を確認できません: {ex.Message}");
                }
            }
        }

        // Stream Deckへアクションの警告表示を要求する。
        private async Task ShowActionAlertAsync(string context, CancellationToken cancellationToken)
        {
            try
            {
                await SendAsync(new { @event = "showAlert", context }, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException)
            {
                Console.Error.WriteLine($"Stream Deckにエラー表示を送信できません: {ex.Message}");
            }
        }

        // 分割されて届くWebSocketメッセージを結合し、JSONとして読み取る。
        private async Task<JsonElement?> ReceiveMessageAsync(CancellationToken cancellationToken)
        {
            await _readLock.WaitAsync(cancellationToken);
            try
            {
                using var buffer = new MemoryStream();
                var chunk = new byte[8192];
                WebSocketReceiveResult result;
                do
                {
                    result = await _socket.ReceiveAsync(new ArraySegment<byte>(chunk), cancellationToken);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        return null;
                    }
                    if (result.MessageType != WebSocketMessageType.Text)
                    {
                        continue;
                    }
                    if (buffer.Length + result.Count > 1024 * 1024)
                    {
                        throw new InvalidDataException("Stream Deckメッセージが上限を超えています。");
                    }
                    buffer.Write(chunk, 0, result.Count);
                } while (!result.EndOfMessage);

                using var document = JsonDocument.Parse(buffer.ToArray());
                return document.RootElement.Clone();
            }
            finally
            {
                _readLock.Release();
            }
        }

        // 複数処理からの同時送信を防ぎ、Stream Deckへ順番にメッセージを送る。
        private async Task SendAsync(object message, CancellationToken cancellationToken)
        {
            await _sendLock.WaitAsync(cancellationToken);
            try
            {
                await Program.SendAsync(_socket, message, cancellationToken);
            }
            finally
            {
                _sendLock.Release();
            }
        }
    }

    // Stream Deckに保存するアクション設定と、表示対象・アイコンの選択処理を保持する。
    private sealed class ActionSettings
    {
        public string Device { get; init; } = "inzone";
        public string Part { get; init; } = "left";
        public string Command { get; init; } = "";
        public string Icon100 { get; init; } = "";
        public string Icon80 { get; init; } = "";
        public string Icon60 { get; init; } = "";
        public string Icon40 { get; init; } = "";
        public string Icon20 { get; init; } = "";

        // JSON設定を読み込み、未設定値や不正なデバイス値には安全な既定値を使う。
        public static ActionSettings FromJson(JsonElement json) => new()
        {
            Device = ReadString(json, "device", "inzone") == "razer" ? "razer" : "inzone",
            Part = ReadString(json, "part", "left"),
            Command = ReadString(json, "command", ""),
            Icon100 = ReadString(json, "icon100", ""),
            Icon80 = ReadString(json, "icon80", ""),
            Icon60 = ReadString(json, "icon60", ""),
            Icon40 = ReadString(json, "icon40", ""),
            Icon20 = ReadString(json, "icon20", "")
        };

        // INZONE Budsの左右・ケース・左右の低い方から表示する残量を選ぶ。
        public int? Select(BatterySnapshot snapshot) => Part switch
        {
            "right" => snapshot.Right,
            "case" => snapshot.Case,
            "lowest" => Lowest(snapshot.Left, snapshot.Right),
            _ => snapshot.Left
        };

        // 残量の範囲に対応するユーザー設定アイコンを返す。
        public string IconFor(int percent) => percent >= 80 ? Icon100
            : percent >= 60 ? Icon80
            : percent >= 40 ? Icon60
            : percent >= 20 ? Icon40
            : Icon20;

        // 片側の値が欠けていても、取得できた側の残量を利用する。
        private static int? Lowest(int? left, int? right) => (left, right) switch
        {
            (int l, int r) => Math.Min(l, r),
            (int l, null) => l,
            (null, int r) => r,
            _ => null
        };

        // JSONプロパティが文字列の場合だけ読み、型違い・欠落時は既定値を返す。
        private static string ReadString(JsonElement json, string name, string fallback) =>
            json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? fallback
                : fallback;

    }

    private sealed record DeviceBatteryResult(int? Single, BatterySnapshot? Inzone);
}

internal sealed record BatterySnapshot(int? Left, int? Right, int? Case);
