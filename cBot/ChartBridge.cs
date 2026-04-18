using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using cAlgo.API;
using cAlgo.API.Indicators;
using cAlgo.API.Internals;

namespace cAlgo.Indicators
{
    [Indicator(IsOverlay = true, TimeZone = TimeZones.UTC, AccessRights = AccessRights.FullAccess)]
    public class ChartBridge : Indicator
    {
        [Parameter("HTTP Port", DefaultValue = 8765)]
        public int Port { get; set; }

        [Parameter("Max Bars Per Request", DefaultValue = 500, MinValue = 10, MaxValue = 5000)]
        public int MaxBars { get; set; }

        [Parameter("Allow Remote (0.0.0.0)", DefaultValue = false)]
        public bool AllowRemote { get; set; }

        private static readonly CultureInfo Ci = CultureInfo.InvariantCulture;

        private HttpListener _listener;
        private CancellationTokenSource _cts;
        private Task _listenerTask;

        private ExponentialMovingAverage _ema20;
        private ExponentialMovingAverage _ema50;
        private ExponentialMovingAverage _ema200;
        private RelativeStrengthIndex _rsi14;
        private MacdCrossOver _macd;
        private BollingerBands _bb;
        private AverageTrueRange _atr14;

        protected override void Initialize()
        {
            _ema20 = Indicators.ExponentialMovingAverage(Bars.ClosePrices, 20);
            _ema50 = Indicators.ExponentialMovingAverage(Bars.ClosePrices, 50);
            _ema200 = Indicators.ExponentialMovingAverage(Bars.ClosePrices, 200);
            _rsi14 = Indicators.RelativeStrengthIndex(Bars.ClosePrices, 14);
            _macd = Indicators.MacdCrossOver(Bars.ClosePrices, 26, 12, 9);
            _bb = Indicators.BollingerBands(Bars.ClosePrices, 20, 2, MovingAverageType.Simple);
            _atr14 = Indicators.AverageTrueRange(14, MovingAverageType.Simple);

            StartListener();
        }

        public override void Calculate(int index) { }

        private void StartListener()
        {
            try
            {
                _listener = new HttpListener();
                var host = AllowRemote ? "+" : "localhost";
                _listener.Prefixes.Add($"http://{host}:{Port}/");
                if (!AllowRemote) _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
                _listener.Start();
                _cts = new CancellationTokenSource();
                _listenerTask = Task.Run(() => ListenLoop(_cts.Token));
                Print($"ChartBridge listening on http://{(AllowRemote ? "0.0.0.0" : "localhost")}:{Port}/ — symbol={Symbol.Name} tf={TimeFrame}");
            }
            catch (Exception ex)
            {
                Print($"ChartBridge failed to start: {ex.Message}");
            }
        }

        private async Task ListenLoop(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                HttpListenerContext ctx = null;
                try
                {
                    ctx = await _listener.GetContextAsync();
                }
                catch (HttpListenerException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (Exception ex) { Print($"Accept error: {ex.Message}"); continue; }

                _ = Task.Run(() => HandleRequest(ctx));
            }
        }

        private string RunOnMainThread(Func<string> work)
        {
            string result = null;
            Exception err = null;
            var done = new ManualResetEventSlim(false);
            BeginInvokeOnMainThread(() =>
            {
                try { result = work(); }
                catch (Exception e) { err = e; }
                finally { done.Set(); }
            });
            if (!done.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("Main-thread dispatch timed out");
            if (err != null) throw err;
            return result;
        }

        private void HandleRequest(HttpListenerContext ctx)
        {
            string body;
            int status = 200;
            try
            {
                var path = (ctx.Request.Url.AbsolutePath ?? "/").TrimEnd('/').ToLowerInvariant();
                if (path == string.Empty) path = "/";
                var qs = ctx.Request.QueryString;

                switch (path)
                {
                    case "/":
                    case "/status":
                        body = RunOnMainThread(BuildStatus);
                        break;
                    case "/ohlcv":
                    {
                        int n = ParseInt(qs["bars"], 200);
                        body = RunOnMainThread(() => BuildOhlcv(n));
                        break;
                    }
                    case "/indicators":
                    {
                        int n = ParseInt(qs["bars"], 100);
                        body = RunOnMainThread(() => BuildIndicators(n));
                        break;
                    }
                    case "/levels":
                    {
                        int n = ParseInt(qs["lookback"], 300);
                        body = RunOnMainThread(() => BuildLevels(n));
                        break;
                    }
                    default:
                        status = 404;
                        body = "{\"error\":\"not_found\",\"available\":[\"/status\",\"/ohlcv?bars=N\",\"/indicators?bars=N\",\"/levels?lookback=N\"]}";
                        break;
                }
            }
            catch (Exception ex)
            {
                status = 500;
                body = "{\"error\":\"" + Escape(ex.Message) + "\"}";
            }

            try
            {
                var bytes = Encoding.UTF8.GetBytes(body);
                ctx.Response.StatusCode = status;
                ctx.Response.ContentType = "application/json; charset=utf-8";
                ctx.Response.AddHeader("Access-Control-Allow-Origin", "*");
                ctx.Response.AddHeader("Cache-Control", "no-store");
                ctx.Response.ContentLength64 = bytes.Length;
                ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
            }
            catch (Exception ex) { Print($"Response error: {ex.Message}"); }
            finally { try { ctx.Response.Close(); } catch { } }
        }

        private int ParseInt(string s, int def)
        {
            if (!int.TryParse(s, NumberStyles.Integer, Ci, out var v)) return def;
            if (v < 1) v = 1;
            if (v > MaxBars) v = MaxBars;
            return v;
        }

        private static string Escape(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", " ").Replace("\r", " ");
        }

        private static string Num(double v)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return "null";
            return v.ToString(Ci);
        }

        private string BuildStatus()
        {
            int i = Bars.Count - 1;
            var sb = new StringBuilder();
            sb.Append('{');
            sb.Append("\"symbol\":\"").Append(Symbol.Name).Append("\",");
            sb.Append("\"timeframe\":\"").Append(TimeFrame).Append("\",");
            sb.Append("\"bid\":").Append(Num(Symbol.Bid)).Append(',');
            sb.Append("\"ask\":").Append(Num(Symbol.Ask)).Append(',');
            sb.Append("\"spread\":").Append(Num(Symbol.Spread)).Append(',');
            sb.Append("\"digits\":").Append(Symbol.Digits).Append(',');
            sb.Append("\"pip_size\":").Append(Num(Symbol.PipSize)).Append(',');
            sb.Append("\"last_bar_time\":\"").Append(Bars.OpenTimes[i].ToString("yyyy-MM-ddTHH:mm:ssZ")).Append("\",");
            sb.Append("\"last_close\":").Append(Num(Bars.ClosePrices[i])).Append(',');
            sb.Append("\"bars_loaded\":").Append(Bars.Count).Append(',');
            sb.Append("\"account_balance\":").Append(Num(Account.Balance)).Append(',');
            sb.Append("\"account_equity\":").Append(Num(Account.Equity)).Append(',');
            sb.Append("\"account_currency\":\"").Append(Account.Asset.Name).Append("\",");
            sb.Append("\"server_time\":\"").Append(DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ")).Append("\"");
            sb.Append('}');
            return sb.ToString();
        }

        private string BuildOhlcv(int count)
        {
            var sb = new StringBuilder(count * 120);
            sb.Append("{\"symbol\":\"").Append(Symbol.Name).Append("\",\"timeframe\":\"").Append(TimeFrame).Append("\",\"bars\":[");
            int total = Bars.Count;
            int from = Math.Max(0, total - count);
            for (int i = from; i < total; i++)
            {
                if (i > from) sb.Append(',');
                sb.Append("{\"t\":\"").Append(Bars.OpenTimes[i].ToString("yyyy-MM-ddTHH:mm:ssZ")).Append("\",");
                sb.Append("\"o\":").Append(Num(Bars.OpenPrices[i])).Append(',');
                sb.Append("\"h\":").Append(Num(Bars.HighPrices[i])).Append(',');
                sb.Append("\"l\":").Append(Num(Bars.LowPrices[i])).Append(',');
                sb.Append("\"c\":").Append(Num(Bars.ClosePrices[i])).Append(',');
                sb.Append("\"v\":").Append(Bars.TickVolumes[i]).Append('}');
            }
            sb.Append("]}");
            return sb.ToString();
        }

        private string BuildIndicators(int count)
        {
            int last = Bars.Count - 1;
            int from = Math.Max(0, Bars.Count - count);

            var sb = new StringBuilder();
            sb.Append("{\"symbol\":\"").Append(Symbol.Name).Append("\",\"timeframe\":\"").Append(TimeFrame).Append("\",");
            sb.Append("\"last\":{");
            sb.Append("\"close\":").Append(Num(Bars.ClosePrices[last])).Append(',');
            sb.Append("\"ema20\":").Append(Num(_ema20.Result[last])).Append(',');
            sb.Append("\"ema50\":").Append(Num(_ema50.Result[last])).Append(',');
            sb.Append("\"ema200\":").Append(Num(_ema200.Result[last])).Append(',');
            sb.Append("\"rsi14\":").Append(Num(_rsi14.Result[last])).Append(',');
            sb.Append("\"macd\":").Append(Num(_macd.MACD[last])).Append(',');
            sb.Append("\"macd_signal\":").Append(Num(_macd.Signal[last])).Append(',');
            sb.Append("\"macd_histogram\":").Append(Num(_macd.MACD[last] - _macd.Signal[last])).Append(',');
            sb.Append("\"bb_upper\":").Append(Num(_bb.Top[last])).Append(',');
            sb.Append("\"bb_middle\":").Append(Num(_bb.Main[last])).Append(',');
            sb.Append("\"bb_lower\":").Append(Num(_bb.Bottom[last])).Append(',');
            sb.Append("\"atr14\":").Append(Num(_atr14.Result[last]));
            sb.Append("},");
            AppendSeries(sb, "ema20", _ema20.Result, from); sb.Append(',');
            AppendSeries(sb, "ema50", _ema50.Result, from); sb.Append(',');
            AppendSeries(sb, "ema200", _ema200.Result, from); sb.Append(',');
            AppendSeries(sb, "rsi14", _rsi14.Result, from); sb.Append(',');
            AppendSeries(sb, "atr14", _atr14.Result, from);
            sb.Append('}');
            return sb.ToString();
        }

        private void AppendSeries(StringBuilder sb, string name, DataSeries s, int from)
        {
            sb.Append('"').Append(name).Append("\":[");
            for (int i = from; i < Bars.Count; i++)
            {
                if (i > from) sb.Append(',');
                sb.Append(Num(s[i]));
            }
            sb.Append(']');
        }

        private string BuildLevels(int lookback)
        {
            if (lookback > Bars.Count - 6) lookback = Bars.Count - 6;
            int start = Math.Max(2, Bars.Count - lookback);

            var highs = new List<(double price, DateTime t)>();
            var lows = new List<(double price, DateTime t)>();

            for (int i = start; i < Bars.Count - 2; i++)
            {
                double h = Bars.HighPrices[i];
                double l = Bars.LowPrices[i];
                if (h >= Bars.HighPrices[i - 1] && h >= Bars.HighPrices[i - 2] &&
                    h >= Bars.HighPrices[i + 1] && h >= Bars.HighPrices[i + 2])
                    highs.Add((h, Bars.OpenTimes[i]));
                if (l <= Bars.LowPrices[i - 1] && l <= Bars.LowPrices[i - 2] &&
                    l <= Bars.LowPrices[i + 1] && l <= Bars.LowPrices[i + 2])
                    lows.Add((l, Bars.OpenTimes[i]));
            }

            double hi = double.MinValue, lo = double.MaxValue;
            for (int i = start; i < Bars.Count; i++)
            {
                if (Bars.HighPrices[i] > hi) hi = Bars.HighPrices[i];
                if (Bars.LowPrices[i] < lo) lo = Bars.LowPrices[i];
            }

            double last = Bars.ClosePrices[Bars.Count - 1];

            var sb = new StringBuilder();
            sb.Append("{\"symbol\":\"").Append(Symbol.Name).Append("\",\"timeframe\":\"").Append(TimeFrame).Append("\",");
            sb.Append("\"last_close\":").Append(Num(last)).Append(',');
            sb.Append("\"range\":{\"high\":").Append(Num(hi)).Append(",\"low\":").Append(Num(lo)).Append(",\"mid\":").Append(Num((hi + lo) / 2)).Append("},");

            var resistances = highs.Where(x => x.price > last).OrderBy(x => x.price).Take(5).ToList();
            var supports = lows.Where(x => x.price < last).OrderByDescending(x => x.price).Take(5).ToList();

            sb.Append("\"resistance\":[");
            for (int i = 0; i < resistances.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"price\":").Append(Num(resistances[i].price)).Append(",\"time\":\"").Append(resistances[i].t.ToString("yyyy-MM-ddTHH:mm:ssZ")).Append("\"}");
            }
            sb.Append("],\"support\":[");
            for (int i = 0; i < supports.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"price\":").Append(Num(supports[i].price)).Append(",\"time\":\"").Append(supports[i].t.ToString("yyyy-MM-ddTHH:mm:ssZ")).Append("\"}");
            }
            sb.Append("],");
            sb.Append("\"swing_highs_count\":").Append(highs.Count).Append(',');
            sb.Append("\"swing_lows_count\":").Append(lows.Count);
            sb.Append('}');
            return sb.ToString();
        }

        protected override void OnDestroy()
        {
            try { _cts?.Cancel(); } catch { }
            try { _listener?.Stop(); } catch { }
            try { _listener?.Close(); } catch { }
            base.OnDestroy();
        }
    }
}
