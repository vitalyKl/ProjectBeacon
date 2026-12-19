window.beaconShell = {
  listen: function (ref) {
    this.unlisten();
    this._handler = function (e) {
      var key = (e.key || "").toLowerCase();
      if ((e.ctrlKey || e.metaKey) && key === "k") {
        e.preventDefault();
        ref.invokeMethodAsync("ToggleCommand");
      } else if (key === "escape") {
        ref.invokeMethodAsync("CloseCommand");
      } else if (key === "tab") {
        // Focus trap (audit PB-23): the palette is modal, so Tab must not leave
        // it. Keep focus on the query input while the dialog is in the DOM.
        var palette = document.querySelector(".beacon-command");
        if (palette) {
          e.preventDefault();
          var input = palette.querySelector("input");
          if (input && document.activeElement !== input)
            input.focus();
        }
      }
    };
    document.addEventListener("keydown", this._handler);
  },
  unlisten: function () {
    if (this._handler) {
      document.removeEventListener("keydown", this._handler);
      this._handler = null;
    }
  }
};

window.beaconTheme = {
  persist: function (value) {
    document.cookie = "beacon-theme=" + encodeURIComponent(value) + ";path=/;max-age=31536000;samesite=lax";
  },
  read: function () {
    var match = document.cookie.match(/(?:^|; )beacon-theme=([^;]*)/);
    return match ? decodeURIComponent(match[1]) : "";
  },
  apply: function (isDark) {
    var root = document.documentElement;
    root.classList.toggle("beacon-theme-dark", !!isDark);
    root.classList.toggle("beacon-theme-light", !isDark);
    // Keep the browser chrome color in sync with the active theme; the static
    // meta in App.razor is only the pre-circuit default (dark).
    var meta = document.querySelector('meta[name="theme-color"]');
    if (meta) {
      meta.setAttribute("content", isDark ? "#0f1218" : "#f3f5f7");
    }
  },
  systemDark: function () {
    return window.matchMedia("(prefers-color-scheme: dark)").matches;
  },
  watchSystem: function (ref) {
    this.unwatchSystem();
    var mq = window.matchMedia("(prefers-color-scheme: dark)");
    this._mq = mq;
    this._themeHandler = function (e) {
      ref.invokeMethodAsync("SystemThemeChanged", e.matches);
    };
    if (mq.addEventListener)
      mq.addEventListener("change", this._themeHandler);
    else if (mq.addListener)
      mq.addListener(this._themeHandler);
  },
  unwatchSystem: function () {
    if (this._mq && this._themeHandler) {
      if (this._mq.removeEventListener)
        this._mq.removeEventListener("change", this._themeHandler);
      else if (this._mq.removeListener)
        this._mq.removeListener(this._themeHandler);
    }
    this._mq = null;
    this._themeHandler = null;
  }
};


window.beaconAttachments = {
  download: function (fileName, contentType, base64) {
    var binary = atob(base64);
    var bytes = new Uint8Array(binary.length);
    for (var i = 0; i < binary.length; i++)
      bytes[i] = binary.charCodeAt(i);

    var blob = new Blob([bytes], { type: contentType || "application/octet-stream" });
    var url = URL.createObjectURL(blob);
    var link = document.createElement("a");
    link.href = url;
    link.download = fileName || "attachment";
    link.style.display = "none";
    document.body.appendChild(link);
    link.click();
    link.remove();
    window.setTimeout(function () { URL.revokeObjectURL(url); }, 1000);
  }
};

// Used by PageTitleSync: Blazor never pushes <PageTitle> to the document when
// the page tree is interactive without prerender (dotnet/aspnetcore#53917).
window.beaconShell.setTitle = function (title) {
  document.title = title;
};

// Skip-link focus helper (audit PB-21): blazor.web.js's in-page fragment path
// only scrolls; moving focus to <main> (tabindex="-1") is what keyboard and
// screen-reader users actually need after activating the skip link.
window.beaconShell.focusMainContent = function () {
  var main = document.getElementById("beacon-main-content");
  if (main) {
    main.focus({ preventScroll: true });
    main.scrollIntoView({ block: "start" });
  }
};
