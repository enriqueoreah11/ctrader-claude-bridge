#!/usr/bin/env node
import { Server } from "@modelcontextprotocol/sdk/server/index.js";
import { StdioServerTransport } from "@modelcontextprotocol/sdk/server/stdio.js";
import {
  CallToolRequestSchema,
  ListToolsRequestSchema,
} from "@modelcontextprotocol/sdk/types.js";
import { execFile } from "node:child_process";
import { promisify } from "node:util";
import { readFileSync, mkdtempSync, unlinkSync, existsSync } from "node:fs";
import { tmpdir, homedir } from "node:os";
import { join } from "node:path";

const execFileAsync = promisify(execFile);

const CTRADER_HOST = process.env.CTRADER_HOST || "localhost";
const CTRADER_PORT = Number(process.env.CTRADER_PORT || 8765);
const BASE_URL = `http://${CTRADER_HOST}:${CTRADER_PORT}`;
const REQUEST_TIMEOUT_MS = Number(process.env.CTRADER_TIMEOUT_MS || 5000);

async function fetchJson(path) {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), REQUEST_TIMEOUT_MS);
  try {
    const res = await fetch(`${BASE_URL}${path}`, { signal: controller.signal });
    if (!res.ok) throw new Error(`${res.status} ${res.statusText} from ${path}`);
    return await res.json();
  } catch (err) {
    if (err.name === "AbortError") throw new Error(`Timeout after ${REQUEST_TIMEOUT_MS}ms calling ${path}`);
    if (err.cause?.code === "ECONNREFUSED") {
      throw new Error(
        `Connection refused to ${BASE_URL}. Is the ChartBridge indicator running in cTrader? ` +
        `Attach it to a chart and verify the HTTP port matches (${CTRADER_PORT}).`
      );
    }
    throw err;
  } finally {
    clearTimeout(timer);
  }
}

const GOLDFIBBOT_STATE_DIR = process.env.GOLDFIBBOT_STATE_DIR
  || join(homedir(), "Documents", "cAlgo", "GoldFibBot", "state");

function readGoldFibBotState(mode) {
  const file = join(GOLDFIBBOT_STATE_DIR, `goldfibbot_${mode}.json`);
  if (!existsSync(file)) {
    throw new Error(
      `State file not found: ${file}. Make sure GoldFibBot (instance ${mode}) is running and DumpBotStateToDisk() is being called from OnBar.`
    );
  }
  const raw = readFileSync(file, "utf-8");
  const parsed = JSON.parse(raw);
  const tsMs = Date.parse(parsed.timestamp);
  const ageSec = Number.isFinite(tsMs) ? (Date.now() - tsMs) / 1000 : null;
  return { ...parsed, _age_seconds: ageSec, _stale: ageSec != null && ageSec > 300 };
}

async function screencaptureToBase64(extraArgs) {
  const dir = mkdtempSync(join(tmpdir(), "ctrader-shot-"));
  const outPath = join(dir, "shot.png");
  await execFileAsync("screencapture", [...extraArgs, "-t", "png", outPath]);
  const bytes = readFileSync(outPath);
  try { unlinkSync(outPath); } catch { /* ignore */ }
  return { base64: bytes.toString("base64"), bytes: bytes.length };
}

async function listCtraderWindows() {
  const script = `
    tell application "System Events"
      set matchProcs to every process whose name contains "cTrader" or name contains "ctrader"
      if (count of matchProcs) = 0 then return "NONE"
      set lst to {}
      repeat with p in matchProcs
        set pName to name of p
        repeat with w in windows of p
          try
            set wName to name of w
            set {xx, yy} to position of w
            set {ww, hh} to size of w
            set end of lst to pName & "|" & wName & "|" & xx & "," & yy & "," & ww & "," & hh
          end try
        end repeat
      end repeat
      set AppleScript's text item delimiters to linefeed
      return lst as text
    end tell
  `;
  const { stdout } = await execFileAsync("osascript", ["-e", script]);
  const raw = stdout.trim();
  if (raw === "NONE" || raw === "") return [];
  return raw.split("\n").filter(Boolean).map((line, i) => {
    const [proc, title, coords] = line.split("|");
    const [x, y, w, h] = (coords || "").split(",").map((n) => parseInt(n.trim(), 10));
    return { index: i, process: proc, title: title || "(untitled)", x, y, width: w, height: h };
  });
}

async function bringProcessToFront(procName) {
  try {
    await execFileAsync("osascript", [
      "-e",
      `tell application "System Events" to set frontmost of (first process whose name is "${procName}") to true`,
    ]);
    await new Promise((r) => setTimeout(r, 250));
  } catch { /* ignore */ }
}

async function captureCtraderWindow(windowIndex = 0) {
  const wins = await listCtraderWindows();
  if (wins.length === 0) {
    throw new Error(
      "cTrader window not found. Make sure cTrader Desktop is running. " +
      "On macOS you may need to grant Accessibility + Screen Recording permission to your terminal."
    );
  }
  if (windowIndex < 0 || windowIndex >= wins.length) {
    throw new Error(`windowIndex ${windowIndex} out of range (have ${wins.length} windows)`);
  }
  const w = wins[windowIndex];
  if ([w.x, w.y, w.width, w.height].some((n) => Number.isNaN(n))) {
    throw new Error(`Bad coordinates for window "${w.title}"`);
  }
  await bringProcessToFront(w.process);
  const shot = await screencaptureToBase64(["-x", "-R", `${w.x},${w.y},${w.width},${w.height}`]);
  return { ...shot, window: w };
}

async function captureFullscreen() {
  return await screencaptureToBase64(["-x"]);
}

async function captureRegion(x, y, width, height) {
  for (const [k, v] of Object.entries({ x, y, width, height })) {
    if (!Number.isInteger(v)) throw new Error(`${k} must be an integer, got ${v}`);
  }
  if (width <= 0 || height <= 0) throw new Error("width and height must be > 0");
  return await screencaptureToBase64(["-x", "-R", `${x},${y},${width},${height}`]);
}

const TOOLS = [
  {
    name: "get_status",
    description:
      "Returns the current state of the cTrader chart: symbol, timeframe, bid/ask, spread, last bar time, bars loaded, and account balance/equity. Use this first to confirm the bridge is alive and to see which chart Claude is looking at.",
    inputSchema: { type: "object", properties: {}, additionalProperties: false },
  },
  {
    name: "get_ohlcv",
    description:
      "Fetches recent OHLCV candles for the currently active cTrader chart. Each bar has t (UTC ISO time), o, h, l, c, v (tick volume). Use this to analyze price action, compute custom patterns, or backtest ideas against real data — no screenshot needed.",
    inputSchema: {
      type: "object",
      properties: {
        bars: {
          type: "integer",
          description: "Number of most recent bars to return (1–500). Defaults to 200.",
          minimum: 1,
          maximum: 500,
        },
      },
      additionalProperties: false,
    },
  },
  {
    name: "get_indicators",
    description:
      "Returns current and recent values for standard indicators on the active chart: EMA 20/50/200, RSI 14, MACD (26/12/9), Bollinger Bands (20,2), ATR 14. The `last` object holds the latest values; per-indicator arrays hold recent history aligned with `bars`.",
    inputSchema: {
      type: "object",
      properties: {
        bars: {
          type: "integer",
          description: "History length per indicator series (1–500). Defaults to 100.",
          minimum: 1,
          maximum: 500,
        },
      },
      additionalProperties: false,
    },
  },
  {
    name: "get_levels",
    description:
      "Computes support/resistance from swing highs/lows (5-bar pivot) within a lookback window on the active chart. Returns the recent range, the nearest 5 resistances above price, and the nearest 5 supports below price. Faster than reading a screenshot for level-based trade ideas.",
    inputSchema: {
      type: "object",
      properties: {
        lookback: {
          type: "integer",
          description: "Bars to scan for pivots (10–1000). Defaults to 300.",
          minimum: 10,
          maximum: 1000,
        },
      },
      additionalProperties: false,
    },
  },
  {
    name: "get_goldfibbot_state",
    description:
      "Reads the live state of the GoldFibBot trading bot directly from a JSON file it dumps to disk every bar. Returns active Fibonacci levels (bull/bear regular + ghost), all canonical levels (23.6/38.2/50/61.8/70.7/78.6/88.6/100/127.2/161.8%) with exact prices, burned fibs, executed levels, active cascade orders, and account state. Use this instead of get_drawings when the bot's drawings aren't visible through Chart.Objects (cross-plugin visibility bug on cTrader over Wine). Requires DumpBotStateToDisk() to be added to GoldFibBot.OnBar.",
    inputSchema: {
      type: "object",
      properties: {
        mode: {
          type: "string",
          enum: ["bull", "bear", "both"],
          description: "Which GoldFibBot instance to read. Defaults to 'both' (returns both states in one call).",
        },
      },
      additionalProperties: false,
    },
  },
  {
    name: "get_fibonaccis",
    description:
      "Computes Fibonacci retracement levels locally from the highest high and lowest low in the last N bars on the active cTrader chart. Returns the swing endpoints (time + price) and all canonical levels (0%, 23.6%, 38.2%, 50%, 61.8%, 78.6%, 100%, 127.2%, 161.8%, 261.8%) with exact price, distance in pips, and whether each level is above/below current price. Use this when an external bot draws Fibonaccis but their levels aren't in Chart.Objects (e.g. drawn via OnRender or Indicator output series) — the levels may differ from the bot's because swing detection logic differs, but the canonical percentages are identical.",
    inputSchema: {
      type: "object",
      properties: {
        lookback: {
          type: "integer",
          description: "Number of recent bars to scan for the swing high/low (10–1000). Defaults to 100.",
          minimum: 10,
          maximum: 1000,
        },
        direction: {
          type: "string",
          enum: ["auto", "up", "down"],
          description: "Force swing direction. 'auto' picks based on which extreme came first (default). 'up' = bullish retracement (low→high). 'down' = bearish retracement (high→low).",
        },
      },
      additionalProperties: false,
    },
  },
  {
    name: "get_drawings",
    description:
      "Returns every object drawn on the active cTrader chart — manual trendlines, horizontal/vertical lines, rectangles, ellipses, text, icons, and Fibonacci retracement/expansion tools drawn by ANY source (you or a running cBot). Each Fibonacci entry includes all canonical levels (0%, 23.6%, 38.2%, 50%, 61.8%, 78.6%, 100%, 127.2%, 161.8%, 261.8%) with exact price and distance_pips from current price. Use this when a cBot auto-draws Fibonacci and you want Claude to reason about levels numerically (which one is closest, which broke) instead of interpreting a screenshot. Optional filters: `type` (e.g. FibonacciRetracement, TrendLine) and `name` (substring match, e.g. the prefix your bot uses like 'AutoFib').",
    inputSchema: {
      type: "object",
      properties: {
        type: {
          type: "string",
          description: "Filter by ObjectType (case-insensitive). Examples: 'FibonacciRetracement', 'TrendLine', 'HorizontalLine', 'Rectangle', 'Text'.",
        },
        name: {
          type: "string",
          description: "Filter by substring in object name (case-insensitive). Useful to isolate drawings made by a specific bot.",
        },
      },
      additionalProperties: false,
    },
  },
  {
    name: "list_windows",
    description:
      "Lists all visible cTrader Desktop windows on macOS with their titles, process names, and screen coordinates. Call this first when the user has multiple charts/DOMs/sub-windows open and you need to pick which one to capture.",
    inputSchema: { type: "object", properties: {}, additionalProperties: false },
  },
  {
    name: "capture_ctrader_window",
    description:
      "Takes a screenshot of a cTrader Desktop window (the whole app window — watchlist, positions, history, chart, trade panel, everything visible). By default captures the first/main window. Pass windowIndex to target a specific one from list_windows. Requires Screen Recording + Accessibility permission.",
    inputSchema: {
      type: "object",
      properties: {
        windowIndex: {
          type: "integer",
          description: "Zero-based index from list_windows. Defaults to 0 (main window).",
          minimum: 0,
        },
      },
      additionalProperties: false,
    },
  },
  {
    name: "capture_fullscreen",
    description:
      "Takes a screenshot of the entire Mac display. Use when the user has cTrader alongside other apps (TradingView, notes, news) and you need to see everything at once. Requires Screen Recording permission.",
    inputSchema: { type: "object", properties: {}, additionalProperties: false },
  },
  {
    name: "capture_region",
    description:
      "Takes a screenshot of an arbitrary rectangular region on the Mac display, given pixel coordinates. Use to isolate a specific panel (e.g., just the DOM or just the positions grid). Coordinates are in screen pixels with (0,0) at the top-left.",
    inputSchema: {
      type: "object",
      properties: {
        x: { type: "integer", description: "Left edge in pixels" },
        y: { type: "integer", description: "Top edge in pixels" },
        width: { type: "integer", description: "Width in pixels", minimum: 1 },
        height: { type: "integer", description: "Height in pixels", minimum: 1 },
      },
      required: ["x", "y", "width", "height"],
      additionalProperties: false,
    },
  },
];

const server = new Server(
  { name: "ctrader-chart-bridge", version: "1.0.0" },
  { capabilities: { tools: {} } }
);

server.setRequestHandler(ListToolsRequestSchema, async () => ({ tools: TOOLS }));

server.setRequestHandler(CallToolRequestSchema, async (req) => {
  const { name, arguments: args = {} } = req.params;
  try {
    switch (name) {
      case "get_status": {
        const data = await fetchJson("/status");
        return { content: [{ type: "text", text: JSON.stringify(data, null, 2) }] };
      }
      case "get_ohlcv": {
        const bars = args.bars ?? 200;
        const data = await fetchJson(`/ohlcv?bars=${encodeURIComponent(bars)}`);
        return { content: [{ type: "text", text: JSON.stringify(data, null, 2) }] };
      }
      case "get_indicators": {
        const bars = args.bars ?? 100;
        const data = await fetchJson(`/indicators?bars=${encodeURIComponent(bars)}`);
        return { content: [{ type: "text", text: JSON.stringify(data, null, 2) }] };
      }
      case "get_levels": {
        const lookback = args.lookback ?? 300;
        const data = await fetchJson(`/levels?lookback=${encodeURIComponent(lookback)}`);
        return { content: [{ type: "text", text: JSON.stringify(data, null, 2) }] };
      }
      case "get_goldfibbot_state": {
        const mode = args.mode || "both";
        if (mode === "both") {
          const result = {};
          for (const m of ["bull", "bear"]) {
            try { result[m] = readGoldFibBotState(m); }
            catch (err) { result[m] = { error: err.message }; }
          }
          return { content: [{ type: "text", text: JSON.stringify(result, null, 2) }] };
        }
        const data = readGoldFibBotState(mode);
        return { content: [{ type: "text", text: JSON.stringify(data, null, 2) }] };
      }
      case "get_fibonaccis": {
        const params = new URLSearchParams();
        if (args.lookback) params.set("lookback", String(args.lookback));
        if (args.direction) params.set("direction", args.direction);
        const qs = params.toString();
        const data = await fetchJson(`/fibonaccis${qs ? "?" + qs : ""}`);
        return { content: [{ type: "text", text: JSON.stringify(data, null, 2) }] };
      }
      case "get_drawings": {
        const params = new URLSearchParams();
        if (args.type) params.set("type", args.type);
        if (args.name) params.set("name", args.name);
        const qs = params.toString();
        const data = await fetchJson(`/drawings${qs ? "?" + qs : ""}`);
        return { content: [{ type: "text", text: JSON.stringify(data, null, 2) }] };
      }
      case "list_windows": {
        const wins = await listCtraderWindows();
        return { content: [{ type: "text", text: JSON.stringify(wins, null, 2) }] };
      }
      case "capture_ctrader_window": {
        const idx = args.windowIndex ?? 0;
        const { base64, bytes, window } = await captureCtraderWindow(idx);
        return {
          content: [
            {
              type: "text",
              text: `Captured "${window.title}" (${window.process}) — ${window.width}×${window.height}px at (${window.x},${window.y}), ${bytes} bytes.`,
            },
            { type: "image", data: base64, mimeType: "image/png" },
          ],
        };
      }
      case "capture_fullscreen": {
        const { base64, bytes } = await captureFullscreen();
        return {
          content: [
            { type: "text", text: `Captured full Mac display — ${bytes} bytes.` },
            { type: "image", data: base64, mimeType: "image/png" },
          ],
        };
      }
      case "capture_region": {
        const { x, y, width, height } = args;
        const { base64, bytes } = await captureRegion(x, y, width, height);
        return {
          content: [
            { type: "text", text: `Captured region ${width}×${height}px at (${x},${y}) — ${bytes} bytes.` },
            { type: "image", data: base64, mimeType: "image/png" },
          ],
        };
      }
      default:
        return {
          content: [{ type: "text", text: `Unknown tool: ${name}` }],
          isError: true,
        };
    }
  } catch (err) {
    return {
      content: [{ type: "text", text: `Error in ${name}: ${err.message}` }],
      isError: true,
    };
  }
});

async function main() {
  const transport = new StdioServerTransport();
  await server.connect(transport);
  console.error(`ctrader-chart-bridge MCP server started (target ${BASE_URL})`);
}

main().catch((err) => {
  console.error("Fatal:", err);
  process.exit(1);
});
