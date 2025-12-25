/**
 * FCS WebSocket Client Library for C#
 *
 * WebSocket client for real-time Forex, Crypto, and Stock data.
 *
 * Usage:
 *     var client = new FcsClient("YOUR_API_KEY");
 *     client.OnConnected += () => Console.WriteLine("Connected!");
 *     client.OnMessage += (data) => Console.WriteLine(data);
 *     client.Connect();
 *     client.Join("BINANCE:BTCUSDT", "1D");
 *     client.RunForever();
 */

using System;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FcsApi
{
    /// <summary>
    /// FCS WebSocket client for real-time market data streaming.
    /// Provides data for Forex (FX:EURUSD), Crypto (BINANCE:BTCUSDT), and Stocks (NASDAQ:AAPL).
    /// </summary>
    public class FcsClient : IDisposable
    {
        private readonly string _url;
        private readonly string _apiKey;
        private ClientWebSocket _socket;
        private CancellationTokenSource _cts;
        private readonly ConcurrentDictionary<string, SubscriptionInfo> _activeSubscriptions;
        private Timer _heartbeatTimer;
        private int _reconnectDelay = 3000;
        private bool _manualClose = false;
        private bool _isConnected = false;
        private int _countReconnects = 0;
        private int _reconnectLimit = 5;
        private bool _isReconnect = false;

        public bool ShowLogs { get; set; } = false;

        // Events
        public event Action OnConnected;
        public event Action OnReconnected;
        public event Action<JsonElement> OnMessage;
        public event Action<int?, string> OnClose;
        public event Action<Exception> OnError;

        public FcsClient(string apiKey, string url = null)
        {
            _apiKey = apiKey ?? throw new ArgumentNullException(nameof(apiKey), "API Key required");
            _url = url ?? "wss://ws-v4.fcsapi.com/ws";
            _activeSubscriptions = new ConcurrentDictionary<string, SubscriptionInfo>();
        }

        public FcsClient Connect()
        {
            if (string.IsNullOrEmpty(_apiKey))
                throw new InvalidOperationException("API Key required");

            _socket = new ClientWebSocket();
            _cts = new CancellationTokenSource();
            _manualClose = false;

            return this;
        }

        public void RunForever(bool blocking = true)
        {
            if (blocking)
            {
                RunAsync().GetAwaiter().GetResult();
            }
            else
            {
                Task.Run(() => RunAsync());
            }
        }

        public async Task RunAsync()
        {
            var wsUrl = $"{_url}?access_key={_apiKey}";

            try
            {
                await _socket.ConnectAsync(new Uri(wsUrl), _cts.Token);

                if (ShowLogs)
                    Console.WriteLine("[FCS] WebSocket connection opened");

                await ReceiveMessagesAsync();
            }
            catch (Exception ex)
            {
                HandleError(ex);
                HandleClose(null, ex.Message);
            }
        }

        private async Task ReceiveMessagesAsync()
        {
            var buffer = new byte[4096];

            try
            {
                while (_socket.State == WebSocketState.Open && !_cts.Token.IsCancellationRequested)
                {
                    var result = await _socket.ReceiveAsync(new ArraySegment<byte>(buffer), _cts.Token);

                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        HandleClose((int?)result.CloseStatus, result.CloseStatusDescription);
                        break;
                    }

                    if (result.MessageType == WebSocketMessageType.Text)
                    {
                        var message = Encoding.UTF8.GetString(buffer, 0, result.Count);
                        HandleMessage(message);
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                HandleError(ex);
                HandleClose(null, ex.Message);
            }
        }

        public void Disconnect()
        {
            _manualClose = true;
            _isConnected = false;
            StopHeartbeat();

            try
            {
                _cts?.Cancel();
                if (_socket?.State == WebSocketState.Open)
                {
                    _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Client disconnect", CancellationToken.None).Wait();
                }
            }
            catch { }
        }

        public void Join(string symbol, string timeframe)
        {
            if (string.IsNullOrEmpty(symbol) || string.IsNullOrEmpty(timeframe))
            {
                if (ShowLogs)
                    Console.WriteLine("[FCS] Symbol and timeframe are required to join");
                return;
            }

            if (!symbol.Contains(":"))
            {
                if (ShowLogs)
                    Console.WriteLine("[FCS] Symbol must include exchange prefix, e.g., \"BINANCE:BTCUSDT\"");
                return;
            }

            Send(new { type = "join_symbol", symbol, timeframe });
        }

        public void Leave(string symbol, string timeframe)
        {
            if (string.IsNullOrEmpty(symbol) || string.IsNullOrEmpty(timeframe))
                return;

            var key = $"{symbol.ToUpper()}_{timeframe}";
            _activeSubscriptions.TryRemove(key, out _);
            Send(new { type = "leave_symbol", symbol, timeframe });
        }

        public void RemoveAll()
        {
            _activeSubscriptions.Clear();
            Send(new { type = "remove_all" });
        }

        private void RejoinAll()
        {
            foreach (var sub in _activeSubscriptions.Values)
            {
                Send(new { type = "join_symbol", symbol = sub.Symbol, timeframe = sub.Timeframe });
            }
        }

        private bool Send(object data)
        {
            if (_socket == null || !_isConnected)
                return false;

            try
            {
                var json = JsonSerializer.Serialize(data);
                var bytes = Encoding.UTF8.GetBytes(json);
                _socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, _cts.Token).Wait();
                return true;
            }
            catch (Exception ex)
            {
                if (ShowLogs)
                    Console.WriteLine($"[FCS] Send error: {ex.Message}");
                return false;
            }
        }

        private void HandleMessage(string message)
        {
            try
            {
                var data = JsonSerializer.Deserialize<JsonElement>(message);
                var type = data.TryGetProperty("type", out var typeValue) ? typeValue.GetString() : null;

                if (type == "ping")
                {
                    Send(new { type = "pong", timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
                    return;
                }

                if (type == "welcome")
                {
                    _isConnected = true;
                    _countReconnects = 0;
                    RejoinAll();
                    StartHeartbeat();

                    if (_isReconnect)
                        OnReconnected?.Invoke();
                    else
                        OnConnected?.Invoke();
                    return;
                }

                if (type == "message")
                {
                    var shortValue = data.TryGetProperty("short", out var s) ? s.GetString() : null;
                    if (shortValue == "joined_room")
                    {
                        var symbol = data.TryGetProperty("symbol", out var sym) ? sym.GetString() : null;
                        var timeframe = data.TryGetProperty("timeframe", out var tf) ? tf.GetString() : null;

                        if (!string.IsNullOrEmpty(symbol) && !string.IsNullOrEmpty(timeframe))
                        {
                            var key = $"{symbol.ToUpper()}_{timeframe}";
                            _activeSubscriptions[key] = new SubscriptionInfo { Symbol = symbol, Timeframe = timeframe };
                            if (ShowLogs)
                                Console.WriteLine($"[FCS] Subscribed to {symbol} {timeframe}");
                        }
                    }
                }

                OnMessage?.Invoke(data);
            }
            catch (JsonException ex)
            {
                if (ShowLogs)
                    Console.WriteLine($"[FCS] Invalid message from server: {ex.Message}");
            }
        }

        private void HandleError(Exception error)
        {
            if (ShowLogs)
                Console.WriteLine($"[FCS] Error: {error.Message}");
            OnError?.Invoke(error);
        }

        private void HandleClose(int? closeCode, string closeMessage)
        {
            if (ShowLogs)
                Console.WriteLine($"[FCS] Disconnected. Code: {closeCode}, Reason: {closeMessage}");

            _isConnected = false;
            StopHeartbeat();

            OnClose?.Invoke(closeCode, closeMessage);

            if (!_manualClose && _countReconnects < _reconnectLimit)
            {
                _countReconnects++;
                _isReconnect = true;
                if (ShowLogs)
                    Console.WriteLine($"[FCS] Reconnecting in {_reconnectDelay / 1000}s... (attempt {_countReconnects}/{_reconnectLimit})");

                Thread.Sleep(_reconnectDelay);
                Connect();
                RunForever();
            }
        }

        private void StartHeartbeat()
        {
            _heartbeatTimer = new Timer(_ =>
            {
                if (_isConnected)
                {
                    Send(new { type = "ping", timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
                }
            }, null, 25000, 25000);
        }

        private void StopHeartbeat()
        {
            _heartbeatTimer?.Dispose();
            _heartbeatTimer = null;
        }

        public void Dispose()
        {
            Disconnect();
            _socket?.Dispose();
            _cts?.Dispose();
            _heartbeatTimer?.Dispose();
        }

        private class SubscriptionInfo
        {
            public string Symbol { get; set; }
            public string Timeframe { get; set; }
        }
    }
}
