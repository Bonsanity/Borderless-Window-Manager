(() => {
  if (window.__bwmInitialized) return;
  window.__bwmInitialized = true;

  let resizeObserver = null;
  let genericTarget = null;

  function triggerPlayerResize() {
    window.dispatchEvent(new Event("resize"));
  }

  function findBestVideo() {
    const videos = Array.from(document.querySelectorAll("video"));
    if (videos.length === 0) return null;
    videos.sort((a, b) => {
      const ra = a.getBoundingClientRect();
      const rb = b.getBoundingClientRect();
      return rb.width * rb.height - ra.width * ra.height;
    });
    return videos[0];
  }

  function isActive() {
    return (
      document.documentElement.classList.contains("bwm-yt-fullscreen") ||
      document.documentElement.classList.contains("bwm-generic-fullscreen")
    );
  }

  function setFullscreenState(enable) {
    const ytPlayer = document.querySelector("#movie_player, .html5-video-player");

    if (enable) {
      if (ytPlayer) {
        document.documentElement.classList.add("bwm-yt-fullscreen");
      } else {
        const video = findBestVideo();
        if (video) {
          genericTarget = video;
          document.documentElement.classList.add("bwm-generic-fullscreen");
          video.classList.add("bwm-generic-video-target");
        }
      }

      if (!resizeObserver) {
        resizeObserver = new ResizeObserver(() => {
          if (isActive()) {
            triggerPlayerResize();
          }
        });
        resizeObserver.observe(document.documentElement);
      }

      triggerPlayerResize();
      setTimeout(triggerPlayerResize, 120);
      setTimeout(triggerPlayerResize, 350);
    } else {
      document.documentElement.classList.remove("bwm-yt-fullscreen");
      document.documentElement.classList.remove("bwm-generic-fullscreen");
      if (genericTarget) {
        genericTarget.classList.remove("bwm-generic-video-target");
        genericTarget = null;
      }
      if (resizeObserver) {
        resizeObserver.disconnect();
        resizeObserver = null;
      }
      triggerPlayerResize();
      setTimeout(triggerPlayerResize, 120);
    }

    return isActive();
  }

  chrome.runtime.onMessage.addListener((msg, _sender, sendResponse) => {
    if (!msg || !msg.cmd) return;
    if (msg.cmd === "enter_fullscreen") {
      sendResponse({ active: setFullscreenState(true) });
    } else if (msg.cmd === "exit_fullscreen") {
      sendResponse({ active: setFullscreenState(false) });
    } else if (msg.cmd === "toggle_fullscreen") {
      sendResponse({ active: setFullscreenState(!isActive()) });
    } else if (msg.cmd === "ping") {
      sendResponse({ ok: true, active: isActive() });
    }
  });
})();
