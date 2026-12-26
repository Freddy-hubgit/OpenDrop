// Each protocol has an independent 15-second empty-list timer.
function createDiscoveryHint(element) {
  let waiting = false;
  let timer = null;
  function cancel() {
    if (timer !== null) clearTimeout(timer);
    timer = null;
    element.hidden = true;
  }
  function schedule() {
    timer = setTimeout(() => {
      timer = null;
      if (waiting) element.hidden = false;
    }, 15000);
  }
  return {
    update(active, peerCount) {
      const next = Boolean(active) && peerCount === 0;
      if (next === waiting) return;
      waiting = next;
      cancel();
      if (waiting) schedule();
    },
    restart() {
      cancel();
      if (waiting) schedule();
    }
  };
}
