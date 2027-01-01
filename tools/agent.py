"""Client for the app's headless debug mode: python agent.py <command...>  (prints the JSON answer)."""
import sys, time
PIPE = r'\\.\pipe\VRAirBridgeHotspot.Agent'
def call(cmd, tries=1):
    last = None
    for _ in range(tries):
        try:
            with open(PIPE, 'r+b', buffering=0) as f:
                f.write((cmd + '\n').encode('utf-8'))
                out = b''
                while True:
                    try: chunk = f.read(65536)
                    except OSError: break
                    if not chunk: break
                    out += chunk
                return out.decode('utf-8', 'replace')
        except OSError as e:
            last = e; time.sleep(0.5)
    return '{"ok": false, "error": "agent not reachable: %s"}' % str(last).replace('\\', '/').replace('"', "'")
if __name__ == '__main__':
    sys.stdout.reconfigure(encoding='utf-8')
    text = call(' '.join(sys.argv[1:]) or 'ping', tries=3)
    # belt and braces: never show a line that mentions a password
    print('\n'.join(l for l in text.splitlines() if 'passw' not in l.lower() and 'passphrase' not in l.lower()))
