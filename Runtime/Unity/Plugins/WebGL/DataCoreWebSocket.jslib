// Browser WebSockets for DataCore on WebGL, where .NET sockets do not exist. Used by the WebSocket
// message transport (ws://, wss://) and by MQTT over WebSocket (mqtt+ws://, mqtt+wss://).
// C# registers three callbacks once; each socket is addressed by an integer id.
var DataCoreWebSocketLib = {
  $DataCoreWs: { sockets: {}, next: 1, onOpen: 0, onMessage: 0, onClose: 0 },

  DataCore_WsInit: function (onOpen, onMessage, onClose) {
    DataCoreWs.onOpen = onOpen;
    DataCoreWs.onMessage = onMessage;
    DataCoreWs.onClose = onClose;
  },

  // Returns the socket id, or 0 when the URL is refused outright (bad URL, blocked scheme).
  DataCore_WsOpen: function (urlPtr, protocolPtr) {
    var url = UTF8ToString(urlPtr);
    var protocol = protocolPtr ? UTF8ToString(protocolPtr) : '';
    var ws;
    try { ws = protocol ? new WebSocket(url, protocol) : new WebSocket(url); }
    catch (e) { console.warn('DataCore: WebSocket refused', url, e); return 0; }
    var id = DataCoreWs.next++;
    ws.binaryType = 'arraybuffer';
    DataCoreWs.sockets[id] = ws;
    ws.onopen = function () {
      {{{ makeDynCall('vi', 'DataCoreWs.onOpen') }}}(id);
    };
    ws.onmessage = function (ev) {
      var text = typeof ev.data === 'string';
      var bytes = text ? new TextEncoder().encode(ev.data) : new Uint8Array(ev.data);
      var ptr = _malloc(bytes.length > 0 ? bytes.length : 1);
      HEAPU8.set(bytes, ptr);
      try { {{{ makeDynCall('viiii', 'DataCoreWs.onMessage') }}}(id, ptr, bytes.length, text ? 1 : 0); }
      finally { _free(ptr); }
    };
    ws.onclose = function (ev) {
      delete DataCoreWs.sockets[id];
      {{{ makeDynCall('viii', 'DataCoreWs.onClose') }}}(id, ev.code, ev.wasClean ? 1 : 0);
    };
    // 'error' is always followed by 'close', which reports it.
    return id;
  },

  // Returns 1 when queued, 0 when the socket is not open.
  DataCore_WsSend: function (id, ptr, length, text) {
    var ws = DataCoreWs.sockets[id];
    if (!ws || ws.readyState !== 1) return 0;
    var data = HEAPU8.slice(ptr, ptr + length);
    if (text) ws.send(new TextDecoder().decode(data)); else ws.send(data);
    return 1;
  },

  DataCore_WsClose: function (id) {
    var ws = DataCoreWs.sockets[id];
    if (!ws) return;
    try { ws.close(1000); } catch (e) { }
  }
};

autoAddDeps(DataCoreWebSocketLib, '$DataCoreWs');
mergeInto(LibraryManager.library, DataCoreWebSocketLib);
