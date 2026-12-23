(function () {
  var result = { tableCount: 0, domRows: 0, visibleRows: 0, reactPropsNodes: 0, reactFiberNodes: 0, resourcePaths: [], virtualHints: [] };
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
        if (url.origin === location.origin && result.resourcePaths.indexOf(url.pathname) < 0) result.resourcePaths.push(url.pathname);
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