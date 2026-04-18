// ============================================================
//  GoldFibBot.StateDump.cs — Archivo parcial
//
//  Escribe el estado del bot a ~/Documents/cAlgo/GoldFibBot/state/
//  goldfibbot_<mode>.json cada barra (throttled a 5s).
//
//  Propósito: el MCP server lee ESE archivo desde disco, en vez de
//  depender de Chart.Objects del indicator ChartBridge — que no ve
//  lo que dibuja el cBot en cTrader sobre Wine/macOS.
//
//  INSTALACIÓN:
//  1. Copia este archivo a la misma carpeta del resto de GoldFibBot.cs
//  2. En OnBar(), justo después de DetectFibs/DrawFibLevels, agrega:
//
//         DumpBotStateToDisk();
//
//  3. Build (F6) → re-attach el bot
//
//  VERIFICA:
//     cat ~/Documents/cAlgo/GoldFibBot/state/goldfibbot_*.json | jq .
// ============================================================

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Globalization;
using cAlgo.API;

namespace GoldFibBot
{
    public partial class GoldFibBot
    {
        private static readonly CultureInfo _stateCi = CultureInfo.InvariantCulture;
        private DateTime _lastStateDump = DateTime.MinValue;

        /// <summary>
        /// Dumpea el estado activo del bot a un JSON en disco.
        /// Llamar desde OnBar() después de DetectFibs/DrawFibLevels.
        /// Throttled: máximo 1 dump cada 5 segundos.
        /// </summary>
        internal void DumpBotStateToDisk()
        {
            if ((Server.Time - _lastStateDump).TotalSeconds < 5) return;
            _lastStateDump = Server.Time;

            try
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    "cAlgo", "GoldFibBot", "state");
                Directory.CreateDirectory(dir);

                string modeTag = string.IsNullOrEmpty(Instance_Mode) ? "both" : Instance_Mode;
                string file    = Path.Combine(dir, "goldfibbot_" + modeTag + ".json");

                var sb = new StringBuilder(4096);
                sb.Append('{');
                sb.Append("\"timestamp\":\"").Append(Server.Time.ToString("yyyy-MM-ddTHH:mm:ssZ")).Append("\",");
                sb.Append("\"instance_mode\":\"").Append(modeTag).Append("\",");
                sb.Append("\"symbol\":\"").Append(SymbolName).Append("\",");
                sb.Append("\"timeframe\":\"").Append(TimeFrame.ToString()).Append("\",");
                sb.Append("\"bid\":").Append(Symbol.Bid.ToString(_stateCi)).Append(',');
                sb.Append("\"ask\":").Append(Symbol.Ask.ToString(_stateCi)).Append(',');
                sb.Append("\"pip_size\":").Append(Symbol.PipSize.ToString(_stateCi)).Append(',');

                // Fibs principales
                sb.Append("\"bull\":").Append(SerializeFib(_bullHigh, _bullLow, true, false));
                sb.Append(",\"bear\":").Append(SerializeFib(_bearHigh, _bearLow, false, false));

                // Fibs ghost
                sb.Append(",\"bull_ghost\":");
                sb.Append(_bullGhostValid
                    ? SerializeFib(_bullGhostHigh, _bullGhostLow, true, true)
                    : "null");
                sb.Append(",\"bear_ghost\":");
                sb.Append(_bearGhostValid
                    ? SerializeFib(_bearGhostHigh, _bearGhostLow, false, true)
                    : "null");

                // Fibs quemados (ciclo completado)
                sb.Append(",\"burned_fibs\":[");
                bool first = true;
                foreach (var k in _burnedFibs)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append("\"").Append(k.Replace("\"", "\\\"")).Append("\"");
                }
                sb.Append(']');

                // Niveles ejecutados en este ciclo
                sb.Append(",\"executed_levels\":[");
                first = true;
                foreach (var k in _executedLevels)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append("\"").Append(k.Replace("\"", "\\\"")).Append("\"");
                }
                sb.Append(']');

                // Cascada activa
                sb.Append(",\"active_campaign\":");
                if (_activeCampaign != null)
                {
                    sb.Append('{');
                    sb.Append("\"direction\":\"").Append(_activeCampaign.Direction).Append("\",");
                    sb.Append("\"fib_high\":").Append(_activeCampaign.FibHigh.ToString(_stateCi)).Append(',');
                    sb.Append("\"fib_low\":").Append(_activeCampaign.FibLow.ToString(_stateCi)).Append(',');
                    sb.Append("\"is_ghost\":").Append(_activeCampaign.IsGhost ? "true" : "false").Append(',');
                    sb.Append("\"order_count\":").Append(_activeCampaign.OrderIds.Count).Append(',');
                    sb.Append("\"ratios\":[")
                      .Append(string.Join(",", _activeCampaign.Ratios.Select(r => r.ToString(_stateCi))))
                      .Append(']');
                    sb.Append('}');
                }
                else sb.Append("null");

                // Cuenta
                sb.Append(",\"account\":{");
                sb.Append("\"balance\":").Append(Account.Balance.ToString(_stateCi)).Append(',');
                sb.Append("\"equity\":").Append(Account.Equity.ToString(_stateCi)).Append(',');
                sb.Append("\"currency\":\"").Append(Account.Asset.Name).Append('"');
                sb.Append('}');

                // Pending / positions count
                int myPosCount = Positions.Count(p =>
                    p.SymbolName == SymbolName &&
                    p.Label != null && p.Label.StartsWith("GF"));
                int myOrderCount = PendingOrders.Count(po =>
                    po.Label != null && po.Label.StartsWith(CascadePrefix));

                sb.Append(",\"my_positions_count\":").Append(myPosCount);
                sb.Append(",\"my_pending_orders_count\":").Append(myOrderCount);

                sb.Append('}');

                File.WriteAllText(file, sb.ToString());
            }
            catch (Exception ex)
            {
                Print("[StateDump] Error: " + ex.Message);
            }
        }

        private string SerializeFib(double high, double low, bool isBull, bool isGhost)
        {
            if (double.IsNaN(high) || double.IsNaN(low)) return "null";
            double range = high - low;
            if (range <= 0) return "null";

            double last = Bars.ClosePrices[Bars.Count - 1];
            double pip  = Symbol.PipSize;

            var sb = new StringBuilder(512);
            sb.Append('{');
            sb.Append("\"high\":").Append(high.ToString(_stateCi)).Append(',');
            sb.Append("\"low\":").Append(low.ToString(_stateCi)).Append(',');
            sb.Append("\"range_pips\":").Append((range / pip).ToString("F0", _stateCi)).Append(',');
            sb.Append("\"direction\":\"").Append(isBull ? "bull" : "bear").Append("\",");
            sb.Append("\"is_ghost\":").Append(isGhost ? "true" : "false").Append(',');
            sb.Append("\"last_close\":").Append(last.ToString(_stateCi)).Append(',');
            sb.Append("\"levels\":[");

            double[] pcts = { 0, 23.6, 38.2, 50, 55, 61.8, 65, 70.7, 78.6, 88.6, 100, 127.2, 161.8, 261.8 };
            for (int i = 0; i < pcts.Length; i++)
            {
                if (i > 0) sb.Append(',');
                double pct = pcts[i];
                double price = isBull
                    ? high - range * pct / 100.0
                    : low  + range * pct / 100.0;
                double distPips = Math.Abs(price - last) / pip;
                string pos = price > last ? "above" : price < last ? "below" : "at";
                sb.Append('{');
                sb.Append("\"pct\":").Append(pct.ToString(_stateCi)).Append(',');
                sb.Append("\"price\":").Append(price.ToString(_stateCi)).Append(',');
                sb.Append("\"distance_pips\":").Append(distPips.ToString("F1", _stateCi)).Append(',');
                sb.Append("\"position\":\"").Append(pos).Append("\"");
                sb.Append('}');
            }
            sb.Append("]}");
            return sb.ToString();
        }
    }
}
