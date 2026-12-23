(function () {
  // Theo dõi metadata JSON cùng origin; tuyệt đối không lưu body hoặc giá trị bệnh nhân.
  if (!window.__hisNetDiagInstalled) {
    window.__hisNetDiagInstalled = true;
    window.__hisNetDiag = window.__hisNetDiag || [];
    function shape(value) {
      var out = { type: value === null ? 'null' : Array.isArray(value) ? 'array' : typeof value };
      if (Array.isArray(value)) {
        out.length = value.length;
        if (value.length && value[0] && typeof value[0] === 'object')
          out.itemKeys = Object.keys(value[0]).slice(0, 60);
      } else if (value && typeof value === 'object') {
        out.keys = Object.keys(value).slice(0, 80);
        out.arrays = {};
        Object.keys(value).slice(0, 80).forEach(function (k) {
          if (Array.isArray(value[k])) {
            out.arrays[k] = { length: value[k].length };
            if (value[k].length && value[k][0] && typeof value[k][0] === 'object')
              out.arrays[k].itemKeys = Object.keys(value[k][0]).slice(0, 60);
          }
        });
      }
      return out;
    }
    function record(url, method, status, contentType, data) {
      try {
        if (!/json/i.test(contentType || '') && !(data && typeof data === 'object')) return;
        var parsed = data;
        if (typeof data === 'string') { try { parsed = JSON.parse(data); } catch (e) { return; } }
        if (!parsed || typeof parsed !== 'object') return;
        var u = new URL(url, location.href);
        if (u.origin !== location.origin) return;
        window.__hisNetDiag.push({ path: u.pathname, method: method || '', status: status || 0,
          contentType: contentType || '', shape: shape(parsed), at: Date.now() });
        if (window.__hisNetDiag.length > 80) window.__hisNetDiag.shift();
      } catch (e) {}
    }
    try {
      var originalFetch = window.fetch;
      if (originalFetch) window.fetch = function () {
        var args = arguments;
        return originalFetch.apply(this, args).then(function (response) {
          try {
            var url = response.url || (args[0] && args[0].url) || args[0];
            var method = args[1] && args[1].method || 'GET';
            var status = response.status;
            var type = response.headers && response.headers.get('content-type') || '';
            response.clone().text().then(function (body) { record(url, method, status, type, body); }).catch(function(){});
          } catch (e) {}
          return response;
        });
      };
    } catch (e) {}
    try {
      var XHR = window.XMLHttpRequest;
      if (XHR && XHR.prototype) {
        var originalOpen = XHR.prototype.open, originalSend = XHR.prototype.send;
        XHR.prototype.open = function (method, url) {
          this.__hisDiagMethod = method; this.__hisDiagUrl = url;
          return originalOpen.apply(this, arguments);
        };
        XHR.prototype.send = function () {
          this.addEventListener('load', function () {
            try {
              var type = this.getResponseHeader('content-type') || '';
              var body = this.responseType === 'json' ? this.response :
                (this.responseType === '' || this.responseType === 'text' ? this.responseText : null);
              record(this.__hisDiagUrl, this.__hisDiagMethod, this.status, type, body);
            } catch (e) {}
          });
          return originalSend.apply(this, arguments);
        };
      }
    } catch (e) {}
  }
})();

(function () {
  var result = { tableCount: 0, domRows: 0, visibleRows: 0, reactPropsNodes: 0,
    reactFiberNodes: 0, resourcePaths: [], virtualHints: [], jsonResponses: window.__hisNetDiag || [] };
  try {
    var tables = document.querySelectorAll('table._st-table_gefxy_208');
    result.tableCount = tables.length;
    for (var i = 0; i < tables.length; i++) {
      var rows = tables[i].querySelectorAll('tbody tr');
      result.domRows += rows.length;
      for (var j = 0; j < rows.length; j++) if (rows[j].getClientRects().length > 0) result.visibleRows++;
    }
  } catch (e) {}
  try {
    var nodes = document.querySelectorAll('table._st-table_gefxy_208, table._st-table_gefxy_208 *');
    for (var n = 0; n < nodes.length && n < 250; n++) {
      Object.keys(nodes[n]).forEach(function (key) {
        if (key.indexOf('__reactProps$') === 0) result.reactPropsNodes++;
        if (key.indexOf('__reactFiber$') === 0) result.reactFiberNodes++;
      });
    }
  } catch (e) {}
  try {
    var resources = performance.getEntriesByType('resource');
    for (var r = Math.max(0, resources.length - 100); r < resources.length; r++) {
      try {
        var url = new URL(resources[r].name, location.href);
        if (url.origin === location.origin && result.resourcePaths.indexOf(url.pathname) < 0)
          result.resourcePaths.push(url.pathname);
      } catch (e) {}
    }
  } catch (e) {}
  try {
    if (document.querySelector('[aria-rowcount]')) result.virtualHints.push('aria-rowcount');
    if (document.querySelector('[role="grid"]')) result.virtualHints.push('role=grid');
    if (document.querySelector('[class*="virtual"]')) result.virtualHints.push('class virtual');
  } catch (e) {}
  return JSON.stringify(result);
})()