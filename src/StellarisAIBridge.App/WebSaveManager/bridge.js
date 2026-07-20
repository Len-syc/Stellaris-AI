(() => {
  const listeners = new Set();
  let counter = 0;
  window.SaveBridge = {
    send(type, payload = {}) {
      const id = `save-${Date.now()}-${++counter}`;
      window.chrome?.webview?.postMessage({ v: 1, id, type, payload });
      return id;
    },
    onMessage(listener) { listeners.add(listener); return () => listeners.delete(listener); }
  };
  window.chrome?.webview?.addEventListener('message', event => listeners.forEach(listener => listener(event.data)));
})();
