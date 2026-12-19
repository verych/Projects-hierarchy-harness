import base64
import json
import sys
import urllib.request
from pathlib import Path
import websocket

root = Path(__file__).parent
pages = json.load(urllib.request.urlopen('http://127.0.0.1:9227/json/list'))
page = next(p for p in pages if p.get('url', '').startswith('https://app.harness.local/'))
ws = websocket.create_connection(page['webSocketDebuggerUrl'], suppress_origin=True, timeout=400)
seq = 0

def send(method, params):
    global seq
    seq += 1
    ws.send(json.dumps(dict(id=seq, method=method, params=params)))
    while True:
        reply = json.loads(ws.recv())
        if reply.get('id') == seq:
            if 'error' in reply: raise RuntimeError(reply['error'])
            return reply['result']

def evaluate(expression):
    result = send('Runtime.evaluate', dict(expression=expression, awaitPromise=True, returnByValue=True))
    if 'exceptionDetails' in result: raise RuntimeError(result['exceptionDetails'])
    return result['result'].get('value')

evaluate('''window.reviewCall = (operation, payload = {}) => new Promise((resolve, reject) => {
  const requestId = 'review-' + crypto.randomUUID();
  const timer = setTimeout(() => { chrome.webview.removeEventListener('message', receive); reject(new Error('timeout')); }, 30000);
  function receive(e) {
    const result = JSON.parse(e.data);
    if (result.requestId !== requestId) return;
    clearTimeout(timer); chrome.webview.removeEventListener('message', receive);
    result.error ? reject(new Error(JSON.stringify(result.error))) : resolve(result.result);
  }
  chrome.webview.addEventListener('message', receive);
  chrome.webview.postMessage(JSON.stringify({protocolVersion:1, requestId, operation, payload}));
}); true''')

if len(sys.argv) > 1 and sys.argv[1] == 'screenshot':
    result = send('Page.captureScreenshot', dict(format='png'))
    target = root / (sys.argv[2] if len(sys.argv) > 2 else 'ui.png')
    target.write_bytes(base64.b64decode(result['data']))
    print(target)
else:
    expression = Path(sys.argv[1]).read_text(encoding='utf-8-sig') if len(sys.argv) > 1 else 'document.body.innerText'
    print(json.dumps(evaluate(expression), ensure_ascii=True, indent=2))
ws.close()
