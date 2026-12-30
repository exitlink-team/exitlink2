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


// 深色模式：记住选择，并把 data-theme 挂到 <html> 上给 site.css 用
(function () {
  if (window.exitlinkGetTheme) return;
  window.exitlinkGetTheme = function () {
    try { return localStorage.getItem('exitlink-theme') || 'light'; } catch (e) { return 'light'; }
  };
  window.exitlinkApplyTheme = function (mode) {
    document.documentElement.setAttribute('data-theme', mode === 'dark' ? 'dark' : 'light');
  };
  window.exitlinkSetTheme = function (mode) {
    try { localStorage.setItem('exitlink-theme', mode); } catch (e) {}
    window.exitlinkApplyTheme(mode);
  };
  try { window.exitlinkApplyTheme(window.exitlinkGetTheme()); } catch (e) {}
})();


// 客户页自定义列：记住勾了哪些列
(function () {
  if (window.exitlinkGetCustCols) return;
  window.exitlinkGetCustCols = function () { try { return localStorage.getItem('exitlink-cust-cols') || null; } catch (e) { return null; } };
  window.exitlinkSetCustCols = function (v) { try { localStorage.setItem('exitlink-cust-cols', v); } catch (e) {} };
  window.exitlinkGetCustViewName = function () { try { return localStorage.getItem('exitlink-cust-view') || null; } catch (e) { return null; } };
  window.exitlinkSetCustViewName = function (v) { try { localStorage.setItem('exitlink-cust-view', v); } catch (e) {} };
})();


// 列表密度：紧凑 / 宽松
(function () {
  if (window.exitlinkGetDensity) return;
  window.exitlinkGetDensity = function () { try { return localStorage.getItem('exitlink-density') || 'loose'; } catch (e) { return 'loose'; } };
  window.exitlinkSetDensity = function (v) { try { localStorage.setItem('exitlink-density', v); } catch (e) {} };
})();
