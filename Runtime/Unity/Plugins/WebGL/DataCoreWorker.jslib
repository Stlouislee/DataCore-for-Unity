// DataCore operators in Web Workers (WebGL). C# (WebWorkerExecutor) sends a request frame — a JSON
// header plus Arrow IPC payloads, see WorkerFrame in WorkerExecution.cs — and gets the reply frame back
// through a callback. Each request runs in a worker from a small pool; cancelling a request terminates
// its worker. Operators are JavaScript (or JS-loaded WASM) registered by name in the worker:
//   DataCore.register('name', function (inputs, params, ctx) { return { outputs: { port: arrowIpcBytes }, metrics: {} }; });
// Built in: 'duckdb.query' (DuckDB-Wasm, loaded from the URL the app configures; never bundled).
var DataCoreWorkerLib = {
  $DCW: {
    callback: 0,
    nextId: 1,
    requests: {},
    idle: [],
    scripts: [],
    defines: [],
    config: {},
    url: null,

    // Runs inside each worker (serialized with toString: it must not use anything from this file).
    main: function () {
      var ops = {};
      var config = {};
      var DataCore = self.DataCore = {
        register: function (name, fn) { ops[name] = fn; },
        config: function () { return config; }
      };
      function u32(b, at) { return (b[at] | (b[at + 1] << 8) | (b[at + 2] << 16) | (b[at + 3] << 24)) >>> 0; }
      function decode(bytes) {
        if (bytes.length < 8 || bytes[0] !== 68 || bytes[1] !== 67 || bytes[2] !== 87 || bytes[3] !== 49)
          throw { code: 'bad_frame', message: 'not a DataCore worker frame' };
        var n = u32(bytes, 4);
        var header = JSON.parse(new TextDecoder().decode(bytes.subarray(8, 8 + n)));
        var at = 8 + n, inputs = {};
        (header.inputs || []).forEach(function (e) {
          if (e.kind === 'table') { inputs[e.port] = bytes.slice(at, at + e.bytes); at += e.bytes; }
          else if (e.kind === 'graph') {
            var nodes = bytes.slice(at, at + e.nodes); at += e.nodes;
            var edges = bytes.slice(at, at + e.edges); at += e.edges;
            inputs[e.port] = { nodes: nodes, edges: edges, key: e.key };
          }
          else inputs[e.port] = e.value;
        });
        return { op: header.op, params: header.params || {}, inputs: inputs };
      }
      function encode(header, blobs) {
        var h = new TextEncoder().encode(JSON.stringify(header));
        var total = 8 + h.length;
        blobs.forEach(function (b) { total += b.length; });
        var out = new Uint8Array(total), n = h.length;
        out.set([68, 67, 87, 49], 0);
        out[4] = n & 255; out[5] = (n >>> 8) & 255; out[6] = (n >>> 16) & 255; out[7] = (n >>> 24) & 255;
        out.set(h, 8);
        var at = 8 + h.length;
        blobs.forEach(function (b) { out.set(b, at); at += b.length; });
        return out;
      }
      function reply(result) {
        var entries = [], blobs = [], outputs = result.outputs || {};
        Object.keys(outputs).sort().forEach(function (port) {
          var v = outputs[port];
          if (v instanceof Uint8Array) { entries.push({ port: port, kind: 'table', bytes: v.length }); blobs.push(v); }
          else if (v && v.nodes instanceof Uint8Array) {
            entries.push({ port: port, kind: 'graph', key: v.key, nodes: v.nodes.length, edges: v.edges.length });
            blobs.push(v.nodes); blobs.push(v.edges);
          }
          else entries.push({ port: port, kind: 'scalar', value: v && Object.prototype.hasOwnProperty.call(v, 'scalar') ? v.scalar : v });
        });
        return encode({ outputs: entries, metrics: result.metrics || {} }, blobs);
      }
      function define(d) { (new Function('DataCore', d.source))(DataCore); }

      // ── DuckDB-Wasm: one database per worker, created on first use ──
      var duck = null;
      function duckdb() {
        if (duck) return duck;
        var cfg = config.duckdb || {};
        if (!cfg.module) return Promise.reject({ code: 'not_configured', message: 'DuckDB-Wasm is not configured: call WebWorkerExecutor.UseDuckDb(moduleUrl) first' });
        duck = import(cfg.module).then(function (m) {
          var bundles = cfg.bundles || m.getJsDelivrBundles();
          return m.selectBundle(bundles).then(function (bundle) {
            var boot = URL.createObjectURL(new Blob(['importScripts("' + bundle.mainWorker + '");'], { type: 'text/javascript' }));
            var db = new m.AsyncDuckDB(new m.VoidLogger(), new Worker(boot));
            return db.instantiate(bundle.mainModule, bundle.pthreadWorker).then(function () {
              URL.revokeObjectURL(boot);
              return db.connectInternal();
            }).then(function (conn) { return { db: db, conn: conn }; });
          });
        });
        duck.catch(function () { duck = null; });
        return duck;
      }
      DataCore.register('duckdb.query', function (inputs, params) {
        return duckdb().then(function (d) {
          var names = Object.keys(inputs);
          var quote = function (n) { return '"' + n.replace(/"/g, '""') + '"'; };
          var chain = Promise.resolve();
          names.forEach(function (n) {
            chain = chain.then(function () { return d.db.runQuery(d.conn, 'DROP TABLE IF EXISTS ' + quote(n)); })
              .then(function () { return d.db.insertArrowFromIPCStream(d.conn, inputs[n], { name: n, create: true }); });
          });
          var result;
          return chain.then(function () { return d.db.runQuery(d.conn, params.sql); })
            .then(function (ipc) { result = ipc; })
            .finally(function () {
              return names.reduce(function (p, n) { return p.then(function () { return d.db.runQuery(d.conn, 'DROP TABLE IF EXISTS ' + quote(n)); }); }, Promise.resolve());
            })
            .then(function () { return { outputs: { result: result } }; });
        }).catch(function (err) {
          throw { code: (err && err.code) || 'duckdb', message: String((err && err.message) || err) };
        });
      });

      self.onmessage = function (e) {
        var m = e.data;
        if (m.type === 'init') {
          config = m.config || {};
          (m.scripts || []).forEach(function (u) { importScripts(u); });
          (m.defines || []).forEach(define);
          return;
        }
        if (m.type === 'script') { importScripts(m.url); return; }
        if (m.type === 'define') { define(m); return; }
        if (m.type === 'config') { config = m.config || {}; return; }
        if (m.type !== 'run') return;
        var id = m.id;
        Promise.resolve().then(function () {
          var req = decode(m.bytes);
          var fn = ops[req.op];
          if (!fn) throw { code: 'unknown_operator', message: "no operator '" + req.op + "' is registered in the worker" };
          return fn(req.inputs, req.params, { config: config });
        }).then(function (result) {
          var bytes = reply(result || {});
          self.postMessage({ id: id, bytes: bytes }, [bytes.buffer]);
        }, function (err) {
          var bytes = encode({ error: { code: (err && err.code) || 'operator_failed', message: String((err && err.message) || err) } }, []);
          self.postMessage({ id: id, bytes: bytes }, [bytes.buffer]);
        });
      };
    },

    workerUrl: function () {
      if (!DCW.url) DCW.url = URL.createObjectURL(new Blob(['(' + DCW.main.toString() + ')();'], { type: 'text/javascript' }));
      return DCW.url;
    },

    spawn: function () {
      var w = new Worker(DCW.workerUrl());
      w.dcBusy = {};
      w.onmessage = function (e) {
        var id = e.data.id;
        delete w.dcBusy[id];
        if (Object.keys(w.dcBusy).length === 0 && DCW.idle.indexOf(w) < 0) { if (DCW.idle.length < 2) DCW.idle.push(w); else w.terminate(); }
        DCW.finish(id, 0, e.data.bytes);
      };
      w.onerror = function (e) {
        e.preventDefault();
        var message = 'worker failed: ' + (e.message || 'error') + (e.filename ? ' (' + e.filename + ':' + e.lineno + ')' : '');
        Object.keys(w.dcBusy).forEach(function (id) { DCW.finish(+id, 1, new TextEncoder().encode(message)); });
        w.dcBusy = {};
        var i = DCW.idle.indexOf(w); if (i >= 0) DCW.idle.splice(i, 1);
        w.terminate();
      };
      w.postMessage({ type: 'init', config: DCW.config, scripts: DCW.scripts, defines: DCW.defines });
      return w;
    },

    broadcast: function (message) {
      DCW.idle.forEach(function (w) { w.postMessage(message); });
      Object.keys(DCW.requests).forEach(function (id) { var w = DCW.requests[id]; if (w) w.postMessage(message); });
    },

    finish: function (id, status, bytes) {
      if (!DCW.requests.hasOwnProperty(id)) return;
      delete DCW.requests[id];
      var ptr = 0, len = 0;
      if (bytes && bytes.length) { len = bytes.length; ptr = _malloc(len); HEAPU8.set(bytes, ptr); }
      {{{ makeDynCall('viiii', 'DCW.callback') }}}(id, status, ptr, len);
    }
  },

  DataCoreWorker_Init: function (callback) { DCW.callback = callback; },

  DataCoreWorker_Configure: function (json) {
    DCW.config = JSON.parse(UTF8ToString(json));
    DCW.broadcast({ type: 'config', config: DCW.config });
  },

  DataCoreWorker_ImportScript: function (url) {
    var u = UTF8ToString(url);
    DCW.scripts.push(u);
    DCW.broadcast({ type: 'script', url: u });
  },

  DataCoreWorker_Define: function (source) {
    var d = { source: UTF8ToString(source) };
    DCW.defines.push(d);
    DCW.broadcast({ type: 'define', source: d.source });
  },

  // Returns the request id; the reply arrives through the callback (status 0: reply frame, 1: worker failure text, 2: cancelled).
  DataCoreWorker_Send: function (data, length) {
    var id = DCW.nextId++;
    var bytes = HEAPU8.slice(data, data + length);
    var w;
    try { w = DCW.idle.pop() || DCW.spawn(); }
    catch (e) {
      DCW.requests[id] = null;
      setTimeout(function () { DCW.finish(id, 1, new TextEncoder().encode('could not start a Web Worker: ' + e)); }, 0);
      return id;
    }
    DCW.requests[id] = w;
    w.dcBusy[id] = true;
    w.postMessage({ type: 'run', id: id, bytes: bytes }, [bytes.buffer]);
    return id;
  },

  // Stops a request by terminating its worker (other requests on it fail as cancelled too).
  DataCoreWorker_Cancel: function (id) {
    var w = DCW.requests[id];
    if (w === undefined) return;
    if (w) {
      var i = DCW.idle.indexOf(w); if (i >= 0) DCW.idle.splice(i, 1);
      w.terminate();
      Object.keys(w.dcBusy).forEach(function (other) { if (+other !== id) DCW.finish(+other, 2, null); });
      w.dcBusy = {};
    }
    DCW.finish(id, 2, null);
  },

  DataCoreWorker_Free: function (ptr) { if (ptr) _free(ptr); }
};

autoAddDeps(DataCoreWorkerLib, '$DCW');
mergeInto(LibraryManager.library, DataCoreWorkerLib);
