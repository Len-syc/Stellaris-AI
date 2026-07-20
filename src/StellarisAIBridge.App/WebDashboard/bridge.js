const VERSION = 1;

function requestId() {
  return globalThis.crypto?.randomUUID?.() ?? `${Date.now()}-${Math.random().toString(16).slice(2)}`;
}

export class DashboardBridge {
  constructor(onMessage) {
    this.onMessage = onMessage;
    if (window.chrome?.webview) {
      window.chrome.webview.addEventListener('message', event => this.onMessage(event.data));
    } else {
      queueMicrotask(() => this.onMessage({ v: VERSION, type: 'dashboard.error', error: '桌面 WebView2 通道不可用。' }));
    }
  }

  send(type, payload = {}) {
    window.chrome?.webview?.postMessage({ v: VERSION, id: requestId(), type, payload });
  }
}
