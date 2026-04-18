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
                    case "/drawings":
                    {
                        string typeFilter = qs["type"];
                        string nameFilter = qs["name"];
                        body = RunOnMainThread(() => BuildDrawings(typeFilter, nameFilter));
                        break;
                    }
                    case "/debug":
                        body = RunOnMainThread(BuildDebug);
                        break;
                    case "/fibonaccis":
                    {
                        int lb = ParseInt(qs["lookback"], 100);
                        string dir = qs["direction"] ?? "auto";
                        body = RunOnMainThread(() => BuildFibonaccis(lb, dir));
                        break;
                    }
                    default:
                        status = 404;
                        body = "{\"error\":\"not_found\",\"available\":[\"/status\",\"/ohlcv?bars=N\",\"/indicators?bars=N\",\"/levels?lookback=N\",\"/drawings?type=X&name=Y\",\"/fibonaccis?lookback=N&direction=auto|up|down\",\"/debug\"]}";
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

        private static readonly double[] FibLevels = { 0, 23.6, 38.2, 50, 61.8, 78.6, 100, 127.2, 161.8, 261.8 };

        private IEnumerable<(ChartObject obj, string area)> EnumerateAllChartObjects()
        {
            foreach (var o in Chart.Objects)
                yield return (o, "chart");
            for (int i = 0; i < Chart.IndicatorAreas.Count; i++)
            {
                var area = Chart.IndicatorAreas[i];
                foreach (var o in area.Objects)
                    yield return (o, "indicator_area_" + i);
            }
        }

        private string BuildDrawings(string typeFilter, string nameFilter)
        {
            var sb = new StringBuilder();
            sb.Append("{\"symbol\":\"").Append(Symbol.Name).Append("\",");
            sb.Append("\"timeframe\":\"").Append(TimeFrame).Append("\",");
            sb.Append("\"last_close\":").Append(Num(Bars.ClosePrices[Bars.Count - 1])).Append(',');
            sb.Append("\"drawings\":[");

            bool first = true;
            int totalMatched = 0;
            foreach (var (obj, area) in EnumerateAllChartObjects())
            {
                if (!string.IsNullOrEmpty(typeFilter) && !obj.ObjectType.ToString().Equals(typeFilter, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!string.IsNullOrEmpty(nameFilter) && (obj.Name == null || obj.Name.IndexOf(nameFilter, StringComparison.OrdinalIgnoreCase) < 0))
                    continue;

                totalMatched++;

                if (!first) sb.Append(',');
                first = false;

                sb.Append('{');
                sb.Append("\"area\":\"").Append(area).Append("\",");
                sb.Append("\"name\":\"").Append(Escape(obj.Name ?? "")).Append("\",");
                sb.Append("\"type\":\"").Append(obj.ObjectType).Append("\",");
                sb.Append("\"is_interactive\":").Append(obj.IsInteractive ? "true" : "false");

                switch (obj)
                {
                    case ChartTrendLine tl:
                        sb.Append(",\"time1\":\"").Append(tl.Time1.ToString("yyyy-MM-ddTHH:mm:ssZ")).Append("\"");
                        sb.Append(",\"y1\":").Append(Num(tl.Y1));
                        sb.Append(",\"time2\":\"").Append(tl.Time2.ToString("yyyy-MM-ddTHH:mm:ssZ")).Append("\"");
                        sb.Append(",\"y2\":").Append(Num(tl.Y2));
                        break;
                    case ChartHorizontalLine hl:
                        sb.Append(",\"y\":").Append(Num(hl.Y));
                        break;
                    case ChartVerticalLine vl:
                        sb.Append(",\"time\":\"").Append(vl.Time.ToString("yyyy-MM-ddTHH:mm:ssZ")).Append("\"");
                        break;
                    case ChartRectangle rect:
                        sb.Append(",\"time1\":\"").Append(rect.Time1.ToString("yyyy-MM-ddTHH:mm:ssZ")).Append("\"");
                        sb.Append(",\"y1\":").Append(Num(rect.Y1));
                        sb.Append(",\"time2\":\"").Append(rect.Time2.ToString("yyyy-MM-ddTHH:mm:ssZ")).Append("\"");
                        sb.Append(",\"y2\":").Append(Num(rect.Y2));
                        break;
                    case ChartEllipse ell:
                        sb.Append(",\"time1\":\"").Append(ell.Time1.ToString("yyyy-MM-ddTHH:mm:ssZ")).Append("\"");
                        sb.Append(",\"y1\":").Append(Num(ell.Y1));
                        sb.Append(",\"time2\":\"").Append(ell.Time2.ToString("yyyy-MM-ddTHH:mm:ssZ")).Append("\"");
                        sb.Append(",\"y2\":").Append(Num(ell.Y2));
                        break;
                    case ChartFibonacciRetracement fib:
                        AppendFib(sb, fib.Time1, fib.Y1, fib.Time2, fib.Y2, "retracement");
                        break;
                    case ChartFibonacciExpansion fex:
                        AppendFib(sb, fex.Time1, fex.Y1, fex.Time2, fex.Y2, "expansion");
                        break;
                    case ChartText txt:
                        sb.Append(",\"time\":\"").Append(txt.Time.ToString("yyyy-MM-ddTHH:mm:ssZ")).Append("\"");
                        sb.Append(",\"y\":").Append(Num(txt.Y));
                        sb.Append(",\"text\":\"").Append(Escape(txt.Text ?? "")).Append("\"");
                        break;
                    case ChartIcon icon:
                        sb.Append(",\"time\":\"").Append(icon.Time.ToString("yyyy-MM-ddTHH:mm:ssZ")).Append("\"");
                        sb.Append(",\"y\":").Append(Num(icon.Y));
                        sb.Append(",\"icon_type\":\"").Append(icon.IconType).Append("\"");
                        break;
                }

                sb.Append('}');
            }

            sb.Append("],\"total\":").Append(totalMatched);
            sb.Append(",\"chart_objects_count\":").Append(Chart.Objects.Count);
            sb.Append(",\"indicator_areas_count\":").Append(Chart.IndicatorAreas.Count);
            sb.Append('}');
            return sb.ToString();
        }

        private string BuildFibonaccis(int lookback, string direction)
        {
            if (lookback > Bars.Count - 2) lookback = Bars.Count - 2;
            int from = Math.Max(0, Bars.Count - lookback);

            int hiIdx = from, loIdx = from;
            double hi = Bars.HighPrices[from];
            double lo = Bars.LowPrices[from];
            for (int i = from + 1; i < Bars.Count; i++)
            {
                if (Bars.HighPrices[i] > hi) { hi = Bars.HighPrices[i]; hiIdx = i; }
                if (Bars.LowPrices[i] < lo) { lo = Bars.LowPrices[i]; loIdx = i; }
            }

            bool isUp;
            if (string.Equals(direction, "up", StringComparison.OrdinalIgnoreCase)) isUp = true;
            else if (string.Equals(direction, "down", StringComparison.OrdinalIgnoreCase)) isUp = false;
            else isUp = loIdx < hiIdx;

            double y1 = isUp ? lo : hi;
            double y2 = isUp ? hi : lo;
            DateTime t1 = isUp ? Bars.OpenTimes[loIdx] : Bars.OpenTimes[hiIdx];
            DateTime t2 = isUp ? Bars.OpenTimes[hiIdx] : Bars.OpenTimes[loIdx];
            double last = Bars.ClosePrices[Bars.Count - 1];

            var sb = new StringBuilder();
            sb.Append("{\"symbol\":\"").Append(Symbol.Name).Append("\",");
            sb.Append("\"timeframe\":\"").Append(TimeFrame).Append("\",");
            sb.Append("\"source\":\"chartbridge-auto-swing\",");
            sb.Append("\"note\":\"Computed locally from swing detection in last N bars. May differ from an external bot's own Fibonacci logic.\",");
            sb.Append("\"lookback_bars\":").Append(lookback).Append(',');
            sb.Append("\"direction\":\"").Append(isUp ? "up" : "down").Append("\",");
            sb.Append("\"swing_low\":{\"price\":").Append(Num(lo)).Append(",\"time\":\"").Append(Bars.OpenTimes[loIdx].ToString("yyyy-MM-ddTHH:mm:ssZ")).Append("\"},");
            sb.Append("\"swing_high\":{\"price\":").Append(Num(hi)).Append(",\"time\":\"").Append(Bars.OpenTimes[hiIdx].ToString("yyyy-MM-ddTHH:mm:ssZ")).Append("\"},");
            sb.Append("\"y1\":").Append(Num(y1)).Append(',');
            sb.Append("\"y2\":").Append(Num(y2)).Append(',');
            sb.Append("\"time1\":\"").Append(t1.ToString("yyyy-MM-ddTHH:mm:ssZ")).Append("\",");
            sb.Append("\"time2\":\"").Append(t2.ToString("yyyy-MM-ddTHH:mm:ssZ")).Append("\",");
            sb.Append("\"last_close\":").Append(Num(last)).Append(',');
            sb.Append("\"levels\":[");
            for (int k = 0; k < FibLevels.Length; k++)
            {
                if (k > 0) sb.Append(',');
                double pct = FibLevels[k];
                double price = y1 + (y2 - y1) * pct / 100.0;
                double distAbs = Math.Abs(price - last);
                double distPips = Symbol.PipSize > 0 ? distAbs / Symbol.PipSize : 0;
                string pos = price > last ? "above" : (price < last ? "below" : "at");
                sb.Append("{\"pct\":").Append(Num(pct))
                  .Append(",\"price\":").Append(Num(price))
                  .Append(",\"distance_pips\":").Append(Num(distPips))
                  .Append(",\"position\":\"").Append(pos).Append("\"}");
            }
            sb.Append("]}");
            return sb.ToString();
        }

        private void AppendFib(StringBuilder sb, DateTime t1, double y1, DateTime t2, double y2, string kind)
        {
            sb.Append(",\"kind\":\"").Append(kind).Append("\"");
            sb.Append(",\"time1\":\"").Append(t1.ToString("yyyy-MM-ddTHH:mm:ssZ")).Append("\"");
            sb.Append(",\"y1\":").Append(Num(y1));
            sb.Append(",\"time2\":\"").Append(t2.ToString("yyyy-MM-ddTHH:mm:ssZ")).Append("\"");
            sb.Append(",\"y2\":").Append(Num(y2));
            sb.Append(",\"direction\":\"").Append(y2 >= y1 ? "up" : "down").Append("\"");
            sb.Append(",\"levels\":[");
            double last = Bars.ClosePrices[Bars.Count - 1];
            for (int k = 0; k < FibLevels.Length; k++)
            {
                if (k > 0) sb.Append(',');
                double pct = FibLevels[k];
                double price = y1 + (y2 - y1) * pct / 100.0;
                double distAbs = Math.Abs(price - last);
                double distPips = Symbol.PipSize > 0 ? distAbs / Symbol.PipSize : 0;
                sb.Append("{\"pct\":").Append(Num(pct))
                  .Append(",\"price\":").Append(Num(price))
                  .Append(",\"distance_pips\":").Append(Num(distPips))
                  .Append("}");
            }
            sb.Append(']');
        }

        private string BuildDebug()
        {
            var sb = new StringBuilder();
            sb.Append("{\"symbol\":\"").Append(Symbol.Name).Append("\",");
            sb.Append("\"timeframe\":\"").Append(TimeFrame).Append("\",");
            sb.Append("\"chart_objects_count\":").Append(Chart.Objects.Count).Append(',');

            sb.Append("\"chart_objects\":[");
            bool first = true;
            foreach (var obj in Chart.Objects)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"name\":\"").Append(Escape(obj.Name ?? "")).Append("\",\"type\":\"").Append(obj.ObjectType).Append("\"}");
            }
            sb.Append("],");

            sb.Append("\"indicator_areas_count\":").Append(Chart.IndicatorAreas.Count).Append(',');
            sb.Append("\"indicator_areas\":[");
            first = true;
            for (int i = 0; i < Chart.IndicatorAreas.Count; i++)
            {
                if (!first) sb.Append(',');
                first = false;
                var area = Chart.IndicatorAreas[i];
                sb.Append("{\"index\":").Append(i).Append(',');
                sb.Append("\"objects_count\":").Append(area.Objects.Count).Append(',');
                sb.Append("\"objects\":[");
                bool first2 = true;
                foreach (var obj in area.Objects)
                {
                    if (!first2) sb.Append(',');
                    first2 = false;
                    sb.Append("{\"name\":\"").Append(Escape(obj.Name ?? "")).Append("\",\"type\":\"").Append(obj.ObjectType).Append("\"}");
                }
                sb.Append("]}");
            }
            sb.Append("]}");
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
