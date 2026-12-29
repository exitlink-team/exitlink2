// Ctrl/⌘ + K 打开全站搜索：不劫持浏览器默认（只在面板里按才拦），输入框聚焦交给 Blazor 弹窗自己处理。
window.exitlinkBindHotkey = function () {
  if (window.__exitlinkHotkeyBound) return;
  window.__exitlinkHotkeyBound = true;
  window.addEventListener('keydown', function (e) {
    var k = (e.key || '').toLowerCase();
    if (k !== 'k' || !(e.ctrlKey || e.metaKey) || e.altKey) return;
    var tag = (document.activeElement && document.activeElement.tagName) || '';
    if (tag === 'INPUT' || tag === 'TEXTAREA') return;
    e.preventDefault();
    var btn = document.getElementById('exitlink-search-btn');
    if (btn) btn.click();
  });
};
window.exitlinkFocusById = function (id) {
  var el = document.getElementById(id);
  if (el) { el.focus(); }
};
