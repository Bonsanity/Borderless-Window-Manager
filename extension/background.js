const BRIDGE_URL = "ws://127.0.0.1:47832";
let ws = null;
let keepAliveTimer = null;

function connectBridge() {
  if (ws && (ws.readyState === WebSocket.OPEN || ws.readyState === WebSocket.CONNECTING)) {
    return;
  }

  try {
    ws = new WebSocket(BRIDGE_URL);

    ws.onopen = () => {
      if (keepAliveTimer) clearInterval(keepAliveTimer);
      keepAliveTimer = setInterval(() => {
        if (ws && ws.readyState === WebSocket.OPEN) {
          ws.send(JSON.stringify({ cmd: "ping" }));
        }
      }, 20000);
    };

    ws.onmessage = async (event) => {
      try {
        const msg = JSON.parse(event.data);
        if (!msg || !msg.cmd || msg.cmd === "pong") return;
        if (
          msg.cmd === "toggle_fullscreen" ||
          msg.cmd === "enter_fullscreen" ||
          msg.cmd === "exit_fullscreen"
        ) {
          await handleWindowCommand(msg.cmd, msg.windowTitle || "");
        }
      } catch (err) {
        console.warn("BWM bridge message error:", err);
      }
    };

    ws.onclose = () => {
      if (keepAliveTimer) {
        clearInterval(keepAliveTimer);
        keepAliveTimer = null;
      }
      ws = null;
    };

    ws.onerror = () => {
      // Handled by onclose
    };
  } catch {
    ws = null;
  }
}

function normalizeTitle(title) {
  return (title || "").replace(/\u200B/g, "").trim().toLowerCase();
}

function detectTitleBrowser(windowTitle) {
  const normalized = normalizeTitle(windowTitle);
  if (!normalized) return null;
  if (normalized.endsWith(" - microsoft edge") || normalized === "microsoft edge") return "edge";
  if (normalized.endsWith(" - google chrome") || normalized === "google chrome") return "chrome";
  if (normalized.endsWith(" - brave") || normalized === "brave") return "brave";
  if (normalized.endsWith(" - vivaldi") || normalized === "vivaldi") return "vivaldi";
  if (normalized.endsWith(" - opera") || normalized === "opera") return "opera";
  return null;
}

function getCurrentBrowserFamily() {
  const ua = (typeof navigator !== "undefined" && navigator.userAgent) ? navigator.userAgent : "";
  if (ua.includes("Edg/")) return "edge";
  if (ua.includes("Vivaldi/")) return "vivaldi";
  if (ua.includes("OPR/")) return "opera";
  if (typeof navigator !== "undefined" && navigator.brave) return "brave";
  if (ua.includes("Chrome/")) return "chrome";
  return null;
}

function isTitleForDifferentBrowser(windowTitle) {
  const titleBrowser = detectTitleBrowser(windowTitle);
  const currentBrowser = getCurrentBrowserFamily();
  if (!titleBrowser || !currentBrowser) return false;
  if (currentBrowser === "chrome" && titleBrowser === "brave") return false;
  return titleBrowser !== currentBrowser;
}

async function findTargetTab(windowTitle, cmd) {
  if (isTitleForDifferentBrowser(windowTitle)) {
    return null;
  }

  const windows = await chrome.windows.getAll({ populate: true, windowTypes: ["normal"] });
  if (!windows.length) return null;

  const normalizedWin = normalizeTitle(windowTitle);

  // 1. Match by active tab title appearing in native OS window title (prefer prefix/longest match)
  if (normalizedWin) {
    let bestTab = null;
    let bestScore = 0;
    let bestLen = 0;
    let bestFocused = false;

    for (const win of windows) {
      const activeTab = win.tabs?.find((t) => t.active);
      const normalizedTab = normalizeTitle(activeTab?.title);
      if (!normalizedTab) continue;

      let score = 0;
      if (
        normalizedWin === normalizedTab ||
        normalizedWin.startsWith(normalizedTab + " - ") ||
        normalizedWin.startsWith(normalizedTab + " and ")
      ) {
        score = 2;
      } else if (normalizedWin.includes(normalizedTab)) {
        score = 1;
      }

      if (
        score > bestScore ||
        (score > 0 && score === bestScore && normalizedTab.length > bestLen) ||
        (score > 0 && score === bestScore && normalizedTab.length === bestLen && Boolean(win.focused) && !bestFocused)
      ) {
        bestTab = activeTab;
        bestScore = score;
        bestLen = normalizedTab.length;
        bestFocused = Boolean(win.focused);
      }
    }

    return bestTab;
  }

  // 2. Fallback to focused browser window's active tab only when no windowTitle was specified and not exiting
  if (cmd === "exit_fullscreen") {
    return null;
  }

  const focused = windows.find((w) => w.focused) || windows[0];
  return focused?.tabs?.find((t) => t.active) || null;
}

async function sendCommandToTab(tabId, cmd) {
  try {
    return await chrome.tabs.sendMessage(tabId, { cmd });
  } catch {
    // Content script wasn't injected yet (e.g., tab opened prior to extension load)
    await chrome.scripting.insertCSS({
      target: { tabId },
      files: ["youtube-fullscreen.css"]
    });
    await chrome.scripting.executeScript({
      target: { tabId },
      files: ["content.js"]
    });
    return await chrome.tabs.sendMessage(tabId, { cmd });
  }
}

async function handleWindowCommand(cmd, windowTitle) {
  const tab = await findTargetTab(windowTitle, cmd);
  if (!tab?.id) return;
  try {
    await sendCommandToTab(tab.id, cmd);
  } catch (err) {
    console.warn("BWM tab command failed:", err);
  }
}

chrome.action.onClicked.addListener(async (tab) => {
  if (!tab?.id) return;
  try {
    await sendCommandToTab(tab.id, "toggle_fullscreen");
  } catch (err) {
    console.warn("BWM action click failed:", err);
  }
});

chrome.alarms.create("bwm-reconnect", { periodInMinutes: 0.5 });
chrome.alarms.onAlarm.addListener((alarm) => {
  if (alarm.name === "bwm-reconnect") {
    connectBridge();
  }
});

chrome.runtime.onStartup.addListener(connectBridge);
chrome.runtime.onInstalled.addListener(connectBridge);

connectBridge();
