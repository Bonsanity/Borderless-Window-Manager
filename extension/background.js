const BRIDGE_BASE_URL = "ws://127.0.0.1:47832";
let ws = null;
let keepAliveTimer = null;
let cachedToken = null;
let isConnecting = false;

function detectBrowser() {
  const ua = navigator.userAgent || "";
  if (ua.includes("Edg/")) return "msedge";
  if (ua.includes("Brave")) return "brave";
  if (ua.includes("Vivaldi")) return "vivaldi";
  if (ua.includes("Chrome/")) return "chrome";
  return "";
}

async function loadBridgeToken() {
  if (cachedToken) return cachedToken;
  try {
    const resp = await fetch(chrome.runtime.getURL("bridge-token.json"));
    if (!resp.ok) return null;
    const data = await resp.json();
    if (data && typeof data.token === "string" && data.token.length > 0) {
      cachedToken = data.token;
      return cachedToken;
    }
  } catch {
    // Token file not yet provisioned
  }
  return null;
}

async function syncTabs() {
  if (!ws || ws.readyState !== WebSocket.OPEN) return;
  try {
    const windows = await chrome.windows.getAll({ populate: true, windowTypes: ["normal"] });
    const tabs = [];
    for (const win of windows) {
      const activeTab = win.tabs?.find((t) => t.active);
      if (win.id != null && activeTab?.title) {
        tabs.push({ windowId: win.id, title: activeTab.title });
      }
    }
    if (ws && ws.readyState === WebSocket.OPEN) {
      ws.send(JSON.stringify({ cmd: "register_tabs", browser: detectBrowser(), tabs }));
    }
  } catch (err) {
    console.warn("BWM tab sync error:", err);
  }
}

async function connectBridge() {
  if (isConnecting) return;
  if (ws && (ws.readyState === WebSocket.OPEN || ws.readyState === WebSocket.CONNECTING)) {
    return;
  }

  isConnecting = true;
  try {
    const token = await loadBridgeToken();
    if (!token) return;

    ws = new WebSocket(`${BRIDGE_BASE_URL}/?token=${encodeURIComponent(token)}`);

    ws.onopen = async () => {
      if (keepAliveTimer) clearInterval(keepAliveTimer);
      keepAliveTimer = setInterval(() => {
        if (ws && ws.readyState === WebSocket.OPEN) {
          ws.send(JSON.stringify({ cmd: "ping" }));
        }
      }, 20000);
      await syncTabs();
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
          await handleWindowCommand(
            msg.cmd,
            msg.windowTitle || "",
            typeof msg.targetWindowId === "number" ? msg.targetWindowId : null
          );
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
      cachedToken = null;
    };

    ws.onerror = () => {
      cachedToken = null;
    };
  } catch {
    ws = null;
  } finally {
    isConnecting = false;
  }
}

async function findTargetTab(windowTitle, targetWindowId = null) {
  const windows = await chrome.windows.getAll({ populate: true, windowTypes: ["normal"] });
  if (!windows.length) return null;

  if (typeof targetWindowId === "number") {
    const matchedWin = windows.find((w) => w.id === targetWindowId);
    return matchedWin?.tabs?.find((t) => t.active) || null;
  }

  // Match by active tab title appearing in native OS window title
  if (windowTitle) {
    const lowerWin = windowTitle.toLowerCase();
    for (const win of windows) {
      const activeTab = win.tabs?.find((t) => t.active);
      if (activeTab?.title && lowerWin.includes(activeTab.title.toLowerCase())) {
        return activeTab;
      }
    }
    return null;
  }

  // Fallback only when no window identifier was provided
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

async function handleWindowCommand(cmd, windowTitle, targetWindowId = null) {
  const tab = await findTargetTab(windowTitle, targetWindowId);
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

chrome.tabs.onActivated.addListener(() => {
  void syncTabs();
});
chrome.tabs.onUpdated.addListener((_tabId, changeInfo, tab) => {
  if (tab?.active && (changeInfo.title || changeInfo.status === "complete")) {
    void syncTabs();
  }
});
chrome.tabs.onRemoved.addListener(() => {
  void syncTabs();
});
chrome.windows.onCreated.addListener(() => {
  void syncTabs();
});
chrome.windows.onRemoved.addListener(() => {
  void syncTabs();
});
chrome.windows.onFocusChanged.addListener(() => {
  void syncTabs();
});

chrome.alarms.create("bwm-reconnect", { periodInMinutes: 0.5 });
chrome.alarms.onAlarm.addListener((alarm) => {
  if (alarm.name === "bwm-reconnect") {
    void connectBridge();
  }
});

chrome.runtime.onStartup.addListener(() => {
  void connectBridge();
});
chrome.runtime.onInstalled.addListener(() => {
  void connectBridge();
});

void connectBridge();
