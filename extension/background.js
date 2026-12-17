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

async function findTargetTab(windowTitle) {
  const windows = await chrome.windows.getAll({ populate: true, windowTypes: ["normal"] });
  if (!windows.length) return null;

  // 1. Match by active tab title appearing in native OS window title
  if (windowTitle) {
    const lowerWin = windowTitle.toLowerCase();
    for (const win of windows) {
      const activeTab = win.tabs?.find((t) => t.active);
      if (activeTab?.title && lowerWin.includes(activeTab.title.toLowerCase())) {
        return activeTab;
      }
    }
  }

  // 2. Fallback to focused browser window's active tab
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
  const tab = await findTargetTab(windowTitle);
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
