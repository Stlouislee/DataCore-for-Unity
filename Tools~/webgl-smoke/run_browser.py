"""Serves a WebGL build and runs it in headless Chromium (Playwright); prints the smoke lines and checks them.

usage: python run_browser.py <build-dir> <log-file> <golden-test-file> [timeout-seconds]
"""
import functools, http.server, re, socketserver, sys, threading, time

from playwright.sync_api import sync_playwright

build, log_path, golden_file = sys.argv[1], sys.argv[2], sys.argv[3]
timeout = int(sys.argv[4]) if len(sys.argv) > 4 else 900
BUDGET_TOLERANCE_MS = 4.0   # pump time above the frame budget a frame may take (one slice plus timer resolution)

class Quiet(http.server.SimpleHTTPRequestHandler):
    def log_message(self, *a): pass

handler = functools.partial(Quiet, directory=build)
http.server.SimpleHTTPRequestHandler.extensions_map[".wasm"] = "application/wasm"
server = socketserver.ThreadingTCPServer(("127.0.0.1", 0), handler)
port = server.server_address[1]
threading.Thread(target=server.serve_forever, daemon=True).start()

lines = []
done = threading.Event()
live = open(log_path, "w", encoding="utf-8")   # written as it arrives, for watching a long run

def on_console(msg):
    text = msg.text
    lines.append(f"[{msg.type}] {text}")
    live.write(lines[-1] + "\n"); live.flush()
    if text.startswith("SMOKE DONE") or "SMOKE ERROR" in text:
        done.set()

with sync_playwright() as p:
    browser = p.chromium.launch(headless=True, args=["--enable-unsafe-swiftshader", "--ignore-gpu-blocklist"])
    page = browser.new_page()
    page.on("console", on_console)
    page.on("pageerror", lambda e: lines.append(f"[pageerror] {e}"))
    t0 = time.time()
    page.goto(f"http://127.0.0.1:{port}/index.html")
    while not done.is_set() and time.time() - t0 < timeout:
        page.wait_for_timeout(500)
    lines.append(f"[runner] chromium {browser.version}, {time.time() - t0:.0f} s")
    browser.close()
server.shutdown()

with open(log_path, "w", encoding="utf-8") as f:
    f.write("\n".join(lines) + "\n")

smoke = [l.split("SMOKE ", 1)[1] for l in lines if "SMOKE " in l]
for l in smoke:
    print(l)
print(lines[-1])

golden = dict(re.findall(r'\["(\w+)"\] = "([0-9A-F]{24})"', open(golden_file, encoding="utf-8").read()))
failures = []
if not any(l.startswith("SHIPPED ") and "ok=True" in l.split() for l in smoke):
    failures.append("shipped content was not read and queried (10B-05)")
if not any(l.startswith("DONE") for l in smoke):
    failures.append("the run did not finish (see %s)" % log_path)
budget = float(re.search(r"budget_ms=([\d.]+)", "\n".join(smoke)).group(1)) if any("budget_ms=" in l for l in smoke) else 2.0
for l in smoke:
    m = re.match(r"SLICED (\w+) .*pump_ms\[n=\d+ p50=[\d.]+ p95=([\d.]+) max=([\d.]+)\].* fingerprint=(\w+) equal_inline=(\w+)", l)
    if m:
        op, p95, mx, fp, eq = m.group(1), float(m.group(2)), float(m.group(3)), m.group(4), m.group(5)
        if eq != "True": failures.append(f"{op}: sliced result differs from the one-go run in the browser")
        if mx > budget + BUDGET_TOLERANCE_MS: failures.append(f"{op}: a frame pumped {mx} ms (budget {budget} + {BUDGET_TOLERANCE_MS})")
        if golden.get(op) and golden[op] != fp: print(f"note: {op} fingerprint {fp} differs from the desktop .NET golden {golden[op]} (math library or runtime differences)")
    if l.startswith("CORPUS ") and "equal=False" in l or (l.startswith("CORPUS ") and ("error=" in l or "refused" in l)):
        failures.append(l)
    if l.startswith("DONE ok=False"):
        failures.append("the scene reported a failure")
print("\nRESULT:", "PASS" if not failures else "FAIL")
for f in failures:
    print("  -", f)
sys.exit(0 if not failures else 1)
