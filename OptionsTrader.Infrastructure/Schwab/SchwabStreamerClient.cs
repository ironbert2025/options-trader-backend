using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Linq;
using OptionsTrader.Application.DTOs.Streaming;
using OptionsTrader.Application.Interfaces;

namespace OptionsTrader.Infrastructure.Schwab;

// Hand-rolled client for Schwab's streaming (WebSocket) API — there is no official .NET SDK for
// it. Handles: fetching streamer connection info via REST, connecting, logging in, subscribing
// to CHART_EQUITY (underlying candles), and reconnecting with backoff if the socket drops.
//
// Message shapes (LOGIN/ADD request/response, CHART_EQUITY content field numbers) have been
// confirmed against live traffic — see LogRawMessage/ws_raw.log for the raw dump this was
// validated with.
public class SchwabStreamerClient : ICandleFeed, IAsyncDisposable
{
    private const string UserPreferenceUrl = "https://api.schwabapi.com/trader/v1/userPreference";
    private const string PriceHistoryUrl   = "https://api.schwabapi.com/marketdata/v1/pricehistory";

    private readonly HttpClient _httpClient;
    private readonly SchwabAuthService _authService;
    private readonly string _apiKey;
    private readonly string _apiSecret;
    private readonly string _refreshToken;
    private readonly Func<string, DateTime, Task> _onTokenRenewed;

    private string _storedAccessToken;
    private DateTime _storedExpiresAt;

    private ClientWebSocket? _socket;
    private CancellationTokenSource? _receiveLoopCts;
    private Task? _receiveLoopTask;

    private string _streamerSocketUrl = string.Empty;
    private string _schwabClientCustomerId = string.Empty;
    private string _schwabClientCorrelId = string.Empty;
    private string _schwabClientChannel = string.Empty;
    private string _schwabClientFunctionId = string.Empty;
    private int _requestId;
    private volatile bool _stopRequested;

    // Watchdog: Schwab sends SOMETHING (a candle, or a heartbeat/notify frame — see HandleMessage's
    // catch-all) on a healthy connection well within a minute, even overnight. A dead-but-not-closed
    // socket (NAT/firewall/AV silently dropping the mapping without a TCP RST/FIN) never throws from
    // ReceiveAsync, so nothing in the normal receive loop would ever notice — this is what forces a
    // reconnect in that case instead of waiting forever for an exception that never comes.
    private DateTime _lastMessageReceivedUtc = DateTime.UtcNow;
    private CancellationTokenSource? _watchdogCts;
    private bool _watchdogStarted;
    private static readonly TimeSpan WatchdogCheckInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan WatchdogStaleThreshold = TimeSpan.FromSeconds(60);

    // Per explicit request: only persist raw ticks/L1 ticks to disk from RTH open (9:30 ET)
    // onward — a connection made before the open (premarket) must still drive the live chart via
    // RaiseOnNewCandle/RaiseOnLevelOneTick as usual, just not write premarket data to the tick
    // stores. "Eastern Standard Time" is the Windows TZ id for the whole US Eastern zone
    // (DST-aware despite the name), same convention used elsewhere in this codebase.
    private static readonly TimeZoneInfo EasternZone = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
    private static bool IsAtOrAfterMarketOpen(DateTime utcTime)
    {
        var eastern = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcTime, DateTimeKind.Utc), EasternZone);
        return eastern.TimeOfDay >= new TimeSpan(9, 30, 0);
    }

    // Completed by HandleMessage when the LOGIN response arrives, so ConnectAsync can wait for
    // an actual server-side ack instead of just firing the LOGIN request and returning immediately
    // — sending ADD before LOGIN is acknowledged gets rejected with "STREAM CONNECTION NOT FOUND".
    private TaskCompletionSource? _loginTcs;

    // Every symbol ever passed to SubscribeChartEquity, so a reconnect can automatically
    // re-ADD all of them on the new socket — Schwab drops all subscriptions on disconnect.
    private readonly HashSet<string> _subscribedSymbols = new();

    // Same idea for SubscribeLevelOneEquity — tracked separately since a caller could subscribe
    // to one service without the other.
    private readonly HashSet<string> _levelOneSymbols = new();

    // Futures contracts (LEVELONE_FUTURES) — a separate service with its own field numbering, so
    // tracked separately for the reconnect re-ADD too.
    private readonly HashSet<string> _futuresSymbols = new();

    // Fires once per candle update the streamer sends (Schwab's CHART_EQUITY service pushes a
    // new/updated 1-minute candle per subscribed symbol — one connection can carry several
    // symbols at once, so the symbol is included for the caller to route on).
    public event Action<string, CandleData>? OnNewCandle;

    // Fires on every LEVELONE_EQUITIES last-price update — much higher frequency than
    // CHART_EQUITY (which only pushes once per 1-minute bar). Field numbers (3 = Last Price,
    // 35 = Trade Time) are Schwab's documented Level One Equity indices — same as CHART_EQUITY's
    // mapping.
    // 2026-07-30: the call site in Form1.SetUpLiveFeedAsync is still commented out — the service
    // name used to be wrong ("LEVEL_ONE_EQUITIES", confirmed rejected with code 21 "Bad command
    // formatting" and killed the whole socket over it) and has just been fixed to "LEVELONE_EQUITIES"
    // (confirmed against a working third-party SDK), but re-enabling the call site still needs a
    // live re-test before trusting it in normal use.
    public event Action<string, decimal, DateTime>? OnLevelOneTick;

    // Fires when the socket disconnects unexpectedly (not via StopAsync), before a reconnect
    // attempt — useful for surfacing a status message in the UI.
    public event Action<string>? OnDisconnected;

    // Fires once the server's LOGIN response confirms the connection is live — both on the very
    // first ConnectAsync and on every successful reconnect (ReconnectWithBackoffAsync calls
    // ConnectAsync again, which raises this the same way).
    public event Action? OnConnected;

    public event Action<string>? OnWsStatusEvent;

    private readonly bool _allowRefresh;
    private readonly Func<(string AccessToken, DateTime ExpiresAt)>? _reloadFromDisk;

    public SchwabStreamerClient(
        HttpClient httpClient,
        SchwabAuthService authService,
        string apiKey,
        string apiSecret,
        string refreshToken,
        string storedAccessToken,
        DateTime storedExpiresAt,
        Func<string, DateTime, Task> onTokenRenewed,
        bool allowRefresh = true,
        Func<(string AccessToken, DateTime ExpiresAt)>? reloadFromDisk = null)
    {
        _httpClient        = httpClient;
        _authService       = authService;
        _apiKey            = apiKey;
        _apiSecret         = apiSecret;
        _refreshToken      = refreshToken;
        _storedAccessToken = storedAccessToken;
        _storedExpiresAt   = storedExpiresAt;
        _onTokenRenewed    = onTokenRenewed;
        _allowRefresh      = allowRefresh;
        _reloadFromDisk    = reloadFromDisk;
    }

    private async Task OnTokenRenewedInternal(string newAccessToken, DateTime newExpiresAt)
    {
        _storedAccessToken = newAccessToken;
        _storedExpiresAt   = newExpiresAt;
        await _onTokenRenewed(newAccessToken, newExpiresAt);
    }

    private Task<string> GetTokenAsync() =>
        _authService.GetAccessTokenAsync(
            _apiKey, _apiSecret,
            _storedAccessToken, _storedExpiresAt,
            _refreshToken, OnTokenRenewedInternal,
            _allowRefresh, _reloadFromDisk);

    // Fetches streamerSocketUrl + streamer credentials via the REST "User Preference" endpoint,
    // then opens the WebSocket and logs in. Call SubscribeChartEquity afterwards.
    public async Task ConnectAsync(CancellationToken ct = default)
    {
        // A previous socket left open (e.g. from a reconnect after a drop) still counts as "a
        // connection" on Schwab's side — logging in again before it's actually torn down gets
        // rejected with "another connection for this username and password", which then makes
        // THIS attempt fail too, in a self-inflicted loop. Abort() is used instead of a graceful
        // CloseAsync because the old socket may already be in a broken state that can't complete
        // a close handshake.
        try { _socket?.Abort(); } catch { /* best effort */ }
        try { _socket?.Dispose(); } catch { /* best effort */ }
        _socket = null;

        await FetchStreamerInfoAsync(ct);

        _socket = new ClientWebSocket();
        await _socket.ConnectAsync(new Uri(_streamerSocketUrl), ct);

        _lastMessageReceivedUtc = DateTime.UtcNow;
        _receiveLoopCts = new CancellationTokenSource();
        _receiveLoopTask = Task.Run(() => ReceiveLoopAsync(_receiveLoopCts.Token));

        // Started once for the lifetime of this client (not per-connection/reconnect) — it just
        // watches _lastMessageReceivedUtc and forces a reconnect via _socket.Abort() if it goes
        // stale, regardless of which underlying socket instance is currently live.
        if (!_watchdogStarted)
        {
            _watchdogStarted = true;
            _watchdogCts = new CancellationTokenSource();
            _ = Task.Run(() => WatchdogLoopAsync(_watchdogCts.Token));
        }

        _loginTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await LoginAsync(ct);

        // Wait for the server's LOGIN response before returning — SubscribeChartEquity called
        // too early (before LOGIN is acknowledged) gets rejected with "STREAM CONNECTION NOT
        // FOUND - Please login again." even though the request was sent successfully.
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        using (linkedCts.Token.Register(() => _loginTcs.TrySetCanceled()))
        {
            await _loginTcs.Task;
        }

        OnConnected?.Invoke();
        OnWsStatusEvent?.Invoke("Connected to Schwab streamer");
    }

    // Seeds the chart with the last `days` TRADING days of 1-minute candles so it isn't empty
    // when first opened (the streamer only pushes candles going forward from the moment it
    // connects).
    //
    // Uses explicit startDate/endDate (epoch ms) instead of periodType=day&period=N — Schwab
    // documents that period-based day ranges compute startDate as "endDate - period, EXCLUDING
    // weekends and holidays", which silently drops Saturday/Sunday overnight-session candles no
    // matter how large `days` is. But a plain calendar-day startDate has the opposite problem:
    // requesting "3 days" from a Monday would land on Friday, giving only ~1 trading day of
    // actual session data plus 2 weekend days with no regular session. So startDate is computed
    // by walking back `days` WEEKDAYS (Mon-Fri) — e.g. "3 days" from a Monday reaches back to
    // Wednesday — while the explicit date range still naturally includes any weekend overnight
    // session that falls inside it.
    public async Task<List<CandleData>> GetHistoricalCandlesAsync(string symbol, int days, CancellationToken ct = default)
    {
        var token = await GetTokenAsync();
        var endDate   = DateTimeOffset.UtcNow;
        var startDate = ComputeStartDate(endDate, days);
        var url = $"{PriceHistoryUrl}?symbol={symbol}&periodType=day&frequencyType=minute&frequency=1" +
                  $"&startDate={startDate.ToUnixTimeMilliseconds()}&endDate={endDate.ToUnixTimeMilliseconds()}" +
                  $"&needExtendedHoursData=true";
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

        var response = await _httpClient.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync(ct);
        var root = JsonDocument.Parse(json).RootElement;

        var candles = new List<CandleData>();
        if (!root.TryGetProperty("candles", out var candlesArray)) return candles;

        foreach (var c in candlesArray.EnumerateArray())
        {
            candles.Add(new CandleData
            {
                Open  = c.GetProperty("open").GetDecimal(),
                High  = c.GetProperty("high").GetDecimal(),
                Low   = c.GetProperty("low").GetDecimal(),
                Close = c.GetProperty("close").GetDecimal(),
                Time  = DateTimeOffset.FromUnixTimeMilliseconds(c.GetProperty("datetime").GetInt64()).UtcDateTime
            });
        }
        return candles;
    }

    // Candles of any minute frequency (1, 5, 10, 15, 30) for an explicit time window — used for the
    // futures history (extended hours always included, volume filled), where the day-count based
    // GetHistoricalCandlesAsync above doesn't fit. Works for futures keys ("/MESZ26", confirmed).
    public async Task<List<CandleData>> GetCandlesAsync(string symbol, int frequencyMinutes,
        DateTimeOffset start, DateTimeOffset end, CancellationToken ct = default)
    {
        var token = await GetTokenAsync();
        var url = $"{PriceHistoryUrl}?symbol={Uri.EscapeDataString(symbol)}&periodType=day&frequencyType=minute" +
                  $"&frequency={frequencyMinutes}&startDate={start.ToUnixTimeMilliseconds()}" +
                  $"&endDate={end.ToUnixTimeMilliseconds()}&needExtendedHoursData=true";
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

        var response = await _httpClient.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();

        var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct)).RootElement;
        var candles = new List<CandleData>();
        if (!root.TryGetProperty("candles", out var candlesArray)) return candles;

        foreach (var c in candlesArray.EnumerateArray())
        {
            candles.Add(new CandleData
            {
                Open   = c.GetProperty("open").GetDecimal(),
                High   = c.GetProperty("high").GetDecimal(),
                Low    = c.GetProperty("low").GetDecimal(),
                Close  = c.GetProperty("close").GetDecimal(),
                Volume = c.TryGetProperty("volume", out var v) && v.TryGetInt64(out var vol) ? vol : 0,
                Time   = DateTimeOffset.FromUnixTimeMilliseconds(c.GetProperty("datetime").GetInt64()).UtcDateTime
            });
        }
        return candles;
    }

    // Walks back `tradingDays` weekdays (Mon-Fri) from `from`, so the resulting range always
    // covers that many actual trading sessions regardless of how many weekend days it spans.
    private static DateTimeOffset ComputeStartDate(DateTimeOffset from, int tradingDays)
    {
        var date = from.Date;
        var counted = 0;
        while (counted < tradingDays)
        {
            date = date.AddDays(-1);
            if (date.DayOfWeek != DayOfWeek.Saturday && date.DayOfWeek != DayOfWeek.Sunday)
                counted++;
        }
        return new DateTimeOffset(date, from.Offset);
    }

    private async Task FetchStreamerInfoAsync(CancellationToken ct)
    {
        var token = await GetTokenAsync();
        var request = new HttpRequestMessage(HttpMethod.Get, UserPreferenceUrl);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

        var response = await _httpClient.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync(ct);
        var root = JsonDocument.Parse(json).RootElement;

        // { "streamerInfo": [ { "streamerSocketUrl": "...", "schwabClientCustomerId": "...",
        //   "schwabClientCorrelId": "...", "schwabClientChannel": "...", "schwabClientFunctionId": "..." } ] }
        var info = root.GetProperty("streamerInfo")[0];
        _streamerSocketUrl          = info.GetProperty("streamerSocketUrl").GetString() ?? string.Empty;
        _schwabClientCustomerId     = info.GetProperty("schwabClientCustomerId").GetString() ?? string.Empty;
        _schwabClientCorrelId       = info.GetProperty("schwabClientCorrelId").GetString() ?? string.Empty;
        _schwabClientChannel        = info.GetProperty("schwabClientChannel").GetString() ?? string.Empty;
        _schwabClientFunctionId     = info.GetProperty("schwabClientFunctionId").GetString() ?? string.Empty;
    }

    private async Task LoginAsync(CancellationToken ct)
    {
        var token = await GetTokenAsync();
        var payload = new
        {
            requests = new[]
            {
                new
                {
                    service   = "ADMIN",
                    command   = "LOGIN",
                    requestid = NextRequestId(),
                    SchwabClientCustomerId = _schwabClientCustomerId,
                    SchwabClientCorrelId   = _schwabClientCorrelId,
                    parameters = new
                    {
                        Authorization = token,
                        SchwabClientChannel    = _schwabClientChannel,
                        SchwabClientFunctionId = _schwabClientFunctionId
                    }
                }
            }
        };

        await SendAsync(payload, ct);
    }

    // Subscribes to 1-minute candles for one or more underlyings on this SAME connection —
    // Schwab's CHART_EQUITY ADD accepts a comma-separated "keys" list, so all symbols share the
    // one streaming connection Schwab allows per account. CHART_EQUITY field mapping confirmed
    // against live traffic (key/seq come back as named properties, not numbered fields):
    // 1=duplicate of seq (unused), 2=open, 3=high, 4=low, 5=close, 6=volume, 7=chartTime (epoch ms), 8=chartDay.
    public Task SubscribeChartEquity(IEnumerable<string> symbols, CancellationToken ct = default)
    {
        var symbolList = symbols.ToList();
        foreach (var s in symbolList) _subscribedSymbols.Add(s);

        var payload = new
        {
            requests = new[]
            {
                new
                {
                    service   = "CHART_EQUITY",
                    command   = "ADD",
                    requestid = NextRequestId(),
                    SchwabClientCustomerId = _schwabClientCustomerId,
                    SchwabClientCorrelId   = _schwabClientCorrelId,
                    parameters = new
                    {
                        keys   = string.Join(",", symbolList),
                        fields = "0,1,2,3,4,5,6,7,8"
                    }
                }
            }
        };
        return SendAsync(payload, ct);
    }

    public Task SubscribeChartEquity(string symbol, CancellationToken ct = default) =>
        SubscribeChartEquity(new[] { symbol }, ct);

    // Subscribes to real-time last-price quotes (LEVEL_ONE_EQUITIES) for one or more underlyings
    // — much higher update frequency than CHART_EQUITY's 1-minute bars, used to keep the
    // currently-forming candle's Close tracking the true last trade instead of waiting for the
    // next bar close. Same shared-connection "keys" pattern as SubscribeChartEquity.
    public Task SubscribeLevelOneEquity(IEnumerable<string> symbols, CancellationToken ct = default)
    {
        var symbolList = symbols.ToList();
        foreach (var s in symbolList) _levelOneSymbols.Add(s);

        var payload = new
        {
            requests = new[]
            {
                new
                {
                    service   = "LEVELONE_EQUITIES",
                    command   = "ADD",
                    requestid = NextRequestId(),
                    SchwabClientCustomerId = _schwabClientCustomerId,
                    SchwabClientCorrelId   = _schwabClientCorrelId,
                    parameters = new
                    {
                        keys   = string.Join(",", symbolList),
                        fields = "0,1,2,3,35"
                    }
                }
            }
        };
        return SendAsync(payload, ct);
    }

    public Task SubscribeLevelOneEquity(string symbol, CancellationToken ct = default) =>
        SubscribeLevelOneEquity(new[] { symbol }, ct);

    // Real-time futures quotes (LEVELONE_FUTURES), e.g. "/MESZ26". ADD, not SUBS — SUBS would
    // replace whatever this service already carries. Field numbers are NOT the equities ones:
    // 0=symbol 1=bid 2=ask 3=last 10=quote time 11=trade time (ms epoch) 12=high 13=low 14=close
    // 18=open 24=mark (35 is the expiration date here, unlike equities where it is the trade time).
    // Updates are deltas — a message only carries the fields that changed.
    public Task SubscribeLevelOneFutures(IEnumerable<string> symbols, CancellationToken ct = default)
    {
        var symbolList = symbols.ToList();
        foreach (var s in symbolList) _futuresSymbols.Add(s);

        var payload = new
        {
            requests = new[]
            {
                new
                {
                    service   = "LEVELONE_FUTURES",
                    command   = "ADD",
                    requestid = NextRequestId(),
                    SchwabClientCustomerId = _schwabClientCustomerId,
                    SchwabClientCorrelId   = _schwabClientCorrelId,
                    parameters = new
                    {
                        keys   = string.Join(",", symbolList),
                        fields = "0,1,2,3,10,11,12,13,14,18,24"
                    }
                }
            }
        };
        return SendAsync(payload, ct);
    }

    // Level One quotes of single option contracts (LEVELONE_OPTIONS) — there is no "chain" subscription, each contract is its own key
    // ("IWM   261211C00268000"). Added and removed on the live connection. Fields: 0=symbol 2=bid 3=ask 4=last 8=total volume
    // 10=implied volatility 28=delta 29=gamma 30=theta 31=vega.
    // Updates are deltas — a message only carries the fields that changed, so null = unchanged.
    public event Action<string, OptionStreamUpdate>? OnOptionQuote;

    private readonly HashSet<string> _optionSymbols = new(); // for the re-ADD after a reconnect

    public Task SubscribeLevelOneOptions(IEnumerable<string> contracts, CancellationToken ct = default)
    {
        var list = contracts.ToList();
        lock (_optionSymbols) _optionSymbols.UnionWith(list);
        return SendLevelOneOptions("ADD", list, ct);
    }

    public Task UnsubscribeLevelOneOptions(IEnumerable<string> contracts, CancellationToken ct = default)
    {
        var list = contracts.ToList();
        lock (_optionSymbols) _optionSymbols.ExceptWith(list);
        return SendLevelOneOptions("UNSUBS", list, ct);
    }

    private Task SendLevelOneOptions(string command, IEnumerable<string> contracts, CancellationToken ct)
    {
        var payload = new
        {
            requests = new[]
            {
                new
                {
                    service   = "LEVELONE_OPTIONS",
                    command,
                    requestid = NextRequestId(),
                    SchwabClientCustomerId = _schwabClientCustomerId,
                    SchwabClientCorrelId   = _schwabClientCorrelId,
                    parameters = new
                    {
                        keys   = string.Join(",", contracts),
                        fields = "0,2,3,4,8,10,28,29,30,31"
                    }
                }
            }
        };
        return SendAsync(payload, ct);
    }

    private int NextRequestId() => Interlocked.Increment(ref _requestId);

    private async Task SendAsync(object payload, CancellationToken ct)
    {
        if (_socket is not { State: WebSocketState.Open })
            throw new InvalidOperationException("Streamer socket is not connected.");

        var json  = JsonSerializer.Serialize(payload);
        var bytes = Encoding.UTF8.GetBytes(json);
        await _socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (_socket is { State: WebSocketState.Open } && !ct.IsCancellationRequested)
            {
                using var messageStream = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await _socket.ReceiveAsync(buffer, ct);
                    if (result.MessageType == WebSocketMessageType.Close) break;
                    messageStream.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Close) break;

                _lastMessageReceivedUtc = DateTime.UtcNow;
                var json = Encoding.UTF8.GetString(messageStream.ToArray());
                LogRawMessage(json);
                HandleMessage(json);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on StopAsync/Dispose — not a real disconnect.
            return;
        }
        catch
        {
            // Any other failure means the socket dropped unexpectedly — reconnect below.
        }

        if (!_stopRequested)
            await ReconnectWithBackoffAsync();
    }

    // TEMPORARY: dumps every raw message received from the streamer to disk, one line per
    // message, so the actual Schwab wire format can be inspected and compared against the
    // documented shape this client's parsing assumes. Remove once confirmed against live traffic.
    private const string RawLogPath = @"C:\OptionsTraderPush\ws_raw.log";
    private static readonly object RawLogLock = new();

    private static void LogRawMessage(string json)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(RawLogPath)!);
            lock (RawLogLock)
            {
                File.AppendAllText(RawLogPath, $"[{DateTime.Now:O}] {json}{Environment.NewLine}");
            }
        }
        catch
        {
            // Never let logging break the receive loop.
        }
    }

    private void HandleMessage(string json)
    {
        try
        {
            var root = JsonDocument.Parse(json).RootElement;

            // Command ack payload shape (confirmed against live traffic):
            // { "response": [ { "service": "ADMIN", "command": "LOGIN", "content": { "code": 0, "msg": "..." } } ] }
            if (root.TryGetProperty("response", out var responseArray))
            {
                foreach (var entry in responseArray.EnumerateArray())
                {
                    if (entry.TryGetProperty("service", out var optSvc) && optSvc.GetString() == "LEVELONE_OPTIONS"
                        && entry.TryGetProperty("content", out var optContent)
                        && optContent.TryGetProperty("code", out var optCode) && optCode.TryGetInt32(out var optCodeValue)
                        && optCodeValue != 0)
                    {
                        var optMsg = optContent.TryGetProperty("msg", out var optMsgEl) ? optMsgEl.GetString() : null;
                        OnWsStatusEvent?.Invoke($"Options subscription rejected ({optCodeValue}): {optMsg}");
                        continue;
                    }

                    // A rejected futures ADD (wrong key format, no futures entitlement...) is surfaced
                    // on the status line instead of vanishing — the ack is otherwise ignored.
                    if (entry.TryGetProperty("service", out var futSvc) && futSvc.GetString() == "LEVELONE_FUTURES"
                        && entry.TryGetProperty("content", out var futContent)
                        && futContent.TryGetProperty("code", out var futCode) && futCode.TryGetInt32(out var futCodeValue)
                        && futCodeValue != 0)
                    {
                        var futMsg = futContent.TryGetProperty("msg", out var futMsgEl) ? futMsgEl.GetString() : null;
                        OnWsStatusEvent?.Invoke($"Futures subscription rejected ({futCodeValue}): {futMsg}");
                        continue;
                    }

                    if (!entry.TryGetProperty("service", out var svc) || svc.GetString() != "ADMIN") continue;
                    if (!entry.TryGetProperty("command", out var cmd) || cmd.GetString() != "LOGIN") continue;

                    var code = entry.TryGetProperty("content", out var c) && c.TryGetProperty("code", out var codeEl)
                        ? codeEl.GetInt32() : -1;
                    var msg = entry.TryGetProperty("content", out var c2) && c2.TryGetProperty("msg", out var msgEl)
                        ? msgEl.GetString() : null;

                    if (code == 0) _loginTcs?.TrySetResult();
                    else _loginTcs?.TrySetException(new InvalidOperationException($"Streamer LOGIN failed ({code}): {msg}"));
                }
                return;
            }

            // Data payload shape: { "data": [ { "service": "CHART_EQUITY", "content": [ {...} ] } ] }
            if (!root.TryGetProperty("data", out var dataArray)) return;

            foreach (var entry in dataArray.EnumerateArray())
            {
                if (!entry.TryGetProperty("service", out var svc)) continue;
                var serviceName = svc.GetString();
                if (!entry.TryGetProperty("content", out var content)) continue;

                if (serviceName == "CHART_EQUITY")
                {
                    foreach (var item in content.EnumerateArray())
                    {
                        var symbol = item.TryGetProperty("key", out var keyEl) ? keyEl.GetString() : null;
                        if (string.IsNullOrEmpty(symbol)) continue;

                        var candle = new CandleData
                        {
                            Open  = GetDecimal(item, "2"),
                            High  = GetDecimal(item, "3"),
                            Low   = GetDecimal(item, "4"),
                            Close = GetDecimal(item, "5"),
                            Time  = item.TryGetProperty("7", out var t) && t.TryGetInt64(out var epochMs)
                                ? DateTimeOffset.FromUnixTimeMilliseconds(epochMs).UtcDateTime
                                : DateTime.UtcNow
                        };
                        // Phase 1 of the future offline simulator: capture every live price update
                        // (time + price) per symbol/day now, so there's historical tick data to
                        // replay once that's built (phase 2, later). Only from RTH open onward —
                        // see IsAtOrAfterMarketOpen.
                        if (IsAtOrAfterMarketOpen(candle.Time))
                            TickPriceStore.Append(symbol, candle.Time, candle.Close);

                        RaiseOnNewCandle(symbol, candle);
                    }
                }
                else if (serviceName == "LEVELONE_EQUITIES")
                {
                    foreach (var item in content.EnumerateArray())
                    {
                        var symbol = item.TryGetProperty("key", out var keyEl) ? keyEl.GetString() : null;
                        if (string.IsNullOrEmpty(symbol)) continue;

                        var lastPrice = GetDecimal(item, "3");
                        var tradeTime = item.TryGetProperty("35", out var tt) && tt.TryGetInt64(out var epochMs)
                            ? DateTimeOffset.FromUnixTimeMilliseconds(epochMs).UtcDateTime
                            : DateTime.UtcNow;

                        // Save the raw tick (for tomorrow's comparison against real prices), but
                        // only from RTH open onward — see IsAtOrAfterMarketOpen — and only drive
                        // the live chart off it when it looks like a real trade price, regardless
                        // of the save gate; a missing/mis-mapped field would otherwise show as a
                        // price of 0 on the chart.
                        if (IsAtOrAfterMarketOpen(tradeTime))
                            LevelOneTickStore.Append(symbol, tradeTime, lastPrice);
                        if (lastPrice > 0)
                            RaiseOnLevelOneTick(symbol, lastPrice, tradeTime);
                    }
                }
                else if (serviceName == "LEVELONE_OPTIONS")
                {
                    foreach (var item in content.EnumerateArray())
                    {
                        var contract = item.TryGetProperty("key", out var keyEl) ? keyEl.GetString() : null;
                        if (string.IsNullOrEmpty(contract)) continue;
                        decimal? Value(string field) => item.TryGetProperty(field, out var v) && v.TryGetDecimal(out var d) ? d : null;
                        OnOptionQuote?.Invoke(contract, new OptionStreamUpdate(Value("2"), Value("3"), (long?)Value("8"),
                            Value("10"), Value("28"), Value("29"), Value("30"), Value("31")));
                    }
                }
                else if (serviceName == "LEVELONE_FUTURES")
                {
                    foreach (var item in content.EnumerateArray())
                    {
                        var symbol = item.TryGetProperty("key", out var keyEl) ? keyEl.GetString() : null;
                        if (string.IsNullOrEmpty(symbol)) continue;

                        // Delta updates: a message without field 3 is a bid/ask/size change, not a trade.
                        var lastPrice = GetDecimal(item, "3");
                        if (lastPrice <= 0) continue;

                        // 11 = trade time, 10 = quote time (fallback), both ms since epoch.
                        var tradeTime = item.TryGetProperty("11", out var tt) && tt.TryGetInt64(out var tradeMs) ? DateTimeOffset.FromUnixTimeMilliseconds(tradeMs).UtcDateTime
                                      : item.TryGetProperty("10", out var qt) && qt.TryGetInt64(out var quoteMs) ? DateTimeOffset.FromUnixTimeMilliseconds(quoteMs).UtcDateTime
                                      : DateTime.UtcNow;

                        // No IsAtOrAfterMarketOpen gate: futures trade nearly 24 h and the overnight
                        // session is the point of having them.
                        LevelOneTickStore.Append(symbol, tradeTime, lastPrice);
                        RaiseOnLevelOneTick(symbol, lastPrice, tradeTime);
                    }
                }
            }
        }
        catch
        {
            // Malformed/unexpected message (e.g. heartbeat, notify) — ignore, not fatal.
        }
    }

    private static decimal GetDecimal(JsonElement item, string field) =>
        item.TryGetProperty(field, out var v) && v.TryGetDecimal(out var d) ? d : 0m;

    // OnNewCandle/OnLevelOneTick are multicast events — each ChartPanel (Hourly15/Fifteen_RTH/
    // Fifteen_Full) subscribes independently, all sharing this one SchwabStreamerClient/
    // CandleHubClient instance. A plain "OnNewCandle?.Invoke(...)" calls every subscriber in
    // registration order as ONE delegate chain: if any single subscriber throws, every subscriber
    // registered AFTER it in that same invocation silently never runs — and HandleMessage's own
    // outer try/catch swallows the exception with zero trace, so a bug in (say) the 1h panel's
    // handler can permanently starve the 15m RTH panel of every future tick, forever, with no
    // visible error anywhere. Confirmed happening live: dayreset_debug.log (written from inside
    // Fifteen_RTH's own tick handler) went completely silent for a symbol mid-session while
    // ws_raw.log kept showing fresh CHART_EQUITY for that same symbol arriving normally.
    //
    // Invoking each subscriber individually, in its own try/catch, fixes both problems at once:
    // one throwing handler can no longer block its siblings, and the actual exception (with stack
    // trace) gets written to disk instead of vanishing — so if this happens again, the real cause
    // is finally visible instead of having to infer it from a live console dump.
    private void RaiseOnNewCandle(string symbol, CandleData candle)
    {
        var handlers = OnNewCandle;
        if (handlers == null) return;
        foreach (var handler in handlers.GetInvocationList().Cast<Action<string, CandleData>>())
        {
            try { handler(symbol, candle); }
            catch (Exception ex) { LogHandlerException("OnNewCandle", symbol, ex); }
        }
    }

    private void RaiseOnLevelOneTick(string symbol, decimal price, DateTime tradeTime)
    {
        var handlers = OnLevelOneTick;
        if (handlers == null) return;
        foreach (var handler in handlers.GetInvocationList().Cast<Action<string, decimal, DateTime>>())
        {
            try { handler(symbol, price, tradeTime); }
            catch (Exception ex) { LogHandlerException("OnLevelOneTick", symbol, ex); }
        }
    }

    private const string HandlerExceptionLogPath = @"C:\OptionsData\EventLog\handler_exceptions.log";
    private static readonly object HandlerExceptionLogLock = new();

    private static void LogHandlerException(string eventName, string symbol, Exception ex)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(HandlerExceptionLogPath)!);
            lock (HandlerExceptionLogLock)
            {
                File.AppendAllText(HandlerExceptionLogPath,
                    $"[{DateTime.Now:O}] {eventName} symbol={symbol}{Environment.NewLine}{ex}{Environment.NewLine}{new string('-', 80)}{Environment.NewLine}");
            }
        }
        catch { /* best-effort diagnostic logging — never let this affect the tick handler */ }
    }

    // Retries forever (never gives up — the app should keep trying for as long as it's open
    // during market hours) with a backoff that actually escalates across repeated failures.
    // Each ReceiveLoopAsync exit calls this as a fresh method invocation, so the step index is
    // kept on the instance (_reconnectAttempt) instead of a local array walked once per call —
    // otherwise every failed attempt would restart at the shortest delay forever, hammering the
    // server every ~2s instead of actually backing off.
    private static readonly int[] ReconnectDelaysMs = { 2000, 5000, 10000, 20000, 30000 };
    private int _reconnectAttempt;

    // Forces a reconnect when the socket is still technically open but has gone quiet for too
    // long — a half-dead connection (NAT/firewall/AV silently dropping the mapping without a
    // proper TCP close) never makes ReceiveAsync throw on its own, so ReceiveLoopAsync's normal
    // catch/reconnect path never triggers. Aborting the socket here makes ReceiveAsync fail,
    // which routes through the exact same ReconnectWithBackoffAsync used for a real disconnect.
    private async Task WatchdogLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !_stopRequested)
        {
            try { await Task.Delay(WatchdogCheckInterval, ct); }
            catch (OperationCanceledException) { return; }

            if (_stopRequested) return;
            if (DateTime.UtcNow - _lastMessageReceivedUtc <= WatchdogStaleThreshold) continue;

            OnWsStatusEvent?.Invoke("Streamer watchdog: no data received in over a minute — forcing reconnect...");
            // Reset immediately — ReconnectWithBackoffAsync's own delay (up to 30s) can easily
            // outlast this loop's 15s check interval, and without this the watchdog would keep
            // re-aborting (and re-logging) every tick while the reconnect is already in flight.
            _lastMessageReceivedUtc = DateTime.UtcNow;
            try { _socket?.Abort(); } catch { /* best effort — ReceiveLoopAsync's catch handles the rest */ }
        }
    }

    private async Task ReconnectWithBackoffAsync()
    {
        OnDisconnected?.Invoke("Streamer disconnected — reconnecting...");
        OnWsStatusEvent?.Invoke("Streamer disconnected — reconnecting...");
        while (!_stopRequested)
        {
            var delay = ReconnectDelaysMs[Math.Min(_reconnectAttempt, ReconnectDelaysMs.Length - 1)];
            _reconnectAttempt++;
            await Task.Delay(delay);
            if (_stopRequested) return;

            try
            {
                await ConnectAsync();
                if (_subscribedSymbols.Count > 0)
                    await SubscribeChartEquity(_subscribedSymbols.ToList());
                if (_levelOneSymbols.Count > 0)
                    await SubscribeLevelOneEquity(_levelOneSymbols.ToList());
                if (_futuresSymbols.Count > 0)
                    await SubscribeLevelOneFutures(_futuresSymbols.ToList());
                List<string> options;
                lock (_optionSymbols) options = _optionSymbols.ToList();
                if (options.Count > 0)
                    await SubscribeLevelOneOptions(options);
                _reconnectAttempt = 0;
                return;
            }
            catch
            {
                // Keep retrying at the (now escalated) next delay step.
            }
        }
    }

    public async Task StopAsync()
    {
        _stopRequested = true;
        _receiveLoopCts?.Cancel();
        _watchdogCts?.Cancel();

        if (_socket is { State: WebSocketState.Open })
        {
            try
            {
                await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Client closing", CancellationToken.None);
            }
            catch
            {
                // Best-effort close — socket may already be in a bad state.
            }
        }

        if (_receiveLoopTask != null)
        {
            try { await _receiveLoopTask; } catch { /* already handled inside the loop */ }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _socket?.Dispose();
        _receiveLoopCts?.Dispose();
    }
}

// What one LEVELONE_OPTIONS message changed in a contract; null = not in the message.
public sealed record OptionStreamUpdate(decimal? Bid, decimal? Ask, long? Volume, decimal? Iv, decimal? Delta, decimal? Gamma, decimal? Theta, decimal? Vega);
