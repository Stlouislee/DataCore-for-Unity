"""Opens a WebGL build in headless Chromium and prints everything: console (page and workers), page errors,
failed requests. For investigating a smoke run that hangs.

usage: python debug_browser.py <build-dir> <seconds>
"""
import functools, http.server, socketserver, sys, threading

from playwright.sync_api import sync_playwright

build, seconds = sys.argv[1], int(sys.argv[2])


class Quiet(http.server.SimpleHTTPRequestHandler):
    def log_message(self, *a): pass


server = socketserver.ThreadingTCPServer(("127.0.0.1", 0), functools.partial(Quiet, directory=build))
threading.Thread(target=server.serve_forever, daemon=True).start()


def out(*a):
    print(*a, flush=True)


with sync_playwright() as p:
    browser = p.chromium.launch(headless=True, args=["--enable-unsafe-swiftshader", "--ignore-gpu-blocklist"])
    page = browser.new_page()
    # Log every message to and from workers (type, id, size) and worker errors.
    page.add_init_script("""
      (function () {
        var W = window.Worker;
        window.Worker = function (url, opts) {
          var w = new W(url, opts);
          var post = w.postMessage.bind(w);
          w.postMessage = function (m, t) { console.log('DBG to worker', m && m.type, m && m.id, m && m.bytes ? m.bytes.length : ''); return post(m, t); };
          w.addEventListener('message', function (e) { console.log('DBG from worker', e.data && e.data.id, e.data && e.data.bytes ? e.data.bytes.length : JSON.stringify(e.data).slice(0, 200)); });
          w.addEventListener('error', function (e) { console.log('DBG worker error', e.message, e.filename, e.lineno); });
          return w;
        };
      })();
    """)
    page.on("console", lambda m: out(f"[{m.type}] {m.text[:400]}"))
    page.on("pageerror", lambda e: out("[pageerror]", e))
    page.on("requestfailed", lambda r: out("[requestfailed]", r.url[:160], r.failure))
    page.on("worker", lambda w: (out("[worker]", w.url[:100]), w.on("console", lambda m: out("[worker console]", m.text[:400]))))
    page.goto(f"http://127.0.0.1:{server.server_address[1]}/index.html")
    page.wait_for_timeout(seconds * 1000)
    browser.close()
server.shutdown()
