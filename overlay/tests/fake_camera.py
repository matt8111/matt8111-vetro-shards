#!/usr/bin/env python3
"""A stand-in camera server for the overlay's stream tests: the answer formats of go2rtc, Frigate, Reolink and a few odd cameras.

python3 fake_camera.py PORT FRAMES_DIR
"""
import base64, glob, os, socket, sys, threading, time

PORT = int(sys.argv[1])
FRAMES = [open(p, 'rb').read() for p in sorted(glob.glob(os.path.join(sys.argv[2], '*.jpg')))]


def frames(n=None):
    i = 0
    while n is None or i < n:
        yield FRAMES[i % len(FRAMES)]
        i += 1
        time.sleep(0.05)


def handle(conn):
    try:
        data = b''
        while b'\r\n\r\n' not in data:
            chunk = conn.recv(4096)
            if not chunk:
                return
            data += chunk
        head = data.split(b'\r\n\r\n')[0].decode('latin1')
        line, *hdrs = head.split('\r\n')
        path = line.split(' ')[1]
        h = {k.lower(): v.strip() for k, v in (x.split(':', 1) for x in hdrs if ':' in x)}
        send = conn.sendall

        if path.startswith('/webhook/'):              # Home Assistant's webhook: note the body, answer 200 (or 500 for /webhook/fail)
            n = int(h.get('content-length', '0'))
            body = data.split(b'\r\n\r\n', 1)[1]
            while len(body) < n:
                body += conn.recv(4096)
            with open('/tmp/fake_webhook_%d.jsonl' % PORT, 'ab') as f:
                f.write(path.encode() + b' ' + body + b'\n')
            send(b'HTTP/1.1 500 Internal Server Error\r\nContent-Length: 0\r\n\r\n' if path.startswith('/webhook/fail') else b'HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n')
        elif path.startswith('/live'):                    # endless, for looking at the window
            send(b'HTTP/1.0 200 OK\r\nContent-Type: multipart/x-mixed-replace; boundary=frame\r\n\r\n')
            for f in frames():
                send(b'--frame\r\nContent-Type: image/jpeg\r\nContent-Length: %d\r\n\r\n' % len(f) + f + b'\r\n')
        elif path.startswith('/go2rtc/stream.mjpeg'):   # Content-Length on every part
            send(b'HTTP/1.0 200 OK\r\nContent-Type: multipart/x-mixed-replace; boundary=frame\r\n\r\n')
            for f in frames(6):
                send(b'--frame\r\nContent-Type: image/jpeg\r\nContent-Length: %d\r\n\r\n' % len(f) + f + b'\r\n')
        elif path.startswith('/chunked'):              # HTTP/1.1 chunked, split at odd places
            send(b'HTTP/1.1 200 OK\r\nContent-Type: multipart/x-mixed-replace; boundary="frame"\r\nTransfer-Encoding: chunked\r\n\r\n')
            body = b''.join(b'--frame\r\nContent-Type: image/jpeg\r\nContent-Length: %d\r\n\r\n' % len(f) + f + b'\r\n' for f in FRAMES[:5])
            i = 0
            for size in [7, 333, 1, 4096, 17, 90000]:
                part = body[i:i + size]
                if not part:
                    break
                send(b'%x\r\n' % len(part) + part + b'\r\n')
                i += size
            while i < len(body):
                part = body[i:i + 5000]
                send(b'%x\r\n' % len(part) + part + b'\r\n')
                i += 5000
            send(b'0\r\n\r\n')
        elif path.startswith('/frigate/'):              # no Content-Length, an extra CRLF after each picture
            send(b'HTTP/1.1 200 OK\r\nContent-Type: multipart/x-mixed-replace; boundary=frame\r\n\r\n')
            for f in frames(6):
                send(b'--frame\r\nContent-Type: image/jpeg\r\n\r\n' + f + b'\r\n\r\n')
        elif path.startswith('/dashes'):                # boundary declared with its dashes
            send(b'HTTP/1.0 200 OK\r\nContent-Type: multipart/x-mixed-replace;boundary=--myboundary\r\n\r\n')
            for f in frames(4):
                send(b'--myboundary\r\nContent-Type: image/jpeg\r\n\r\n' + f + b'\r\n')
            send(b'--myboundary--\r\n')
        elif path.startswith('/noboundary'):
            send(b'HTTP/1.0 200 OK\r\nContent-Type: multipart/x-mixed-replace\r\n\r\n')
            for f in frames(4):
                send(b'junk\r\n' + f + b'\r\n')
        elif path.startswith('/snap-nolen'):
            send(b'HTTP/1.0 200 OK\r\nContent-Type: image/jpeg\r\n\r\n' + FRAMES[0])
        elif path.startswith('/snap'):
            send(b'HTTP/1.0 200 OK\r\nContent-Type: image/jpeg\r\nContent-Length: %d\r\n\r\n' % len(FRAMES[1]) + FRAMES[1])
        elif path.startswith('/json'):                  # Reolink answers a bad Snap with JSON and status 200
            body = b'[{"cmd":"Snap","code":1,"error":{"detail":"login failed","rspCode":-6}}]'
            send(b'HTTP/1.0 200 OK\r\nContent-Type: application/json\r\nContent-Length: %d\r\n\r\n' % len(body) + body)
        elif path.startswith('/auth'):
            want = 'Basic ' + base64.b64encode(b'admin:p@ss w').decode()
            if h.get('authorization') == want:
                send(b'HTTP/1.0 200 OK\r\nContent-Type: image/jpeg\r\nContent-Length: %d\r\n\r\n' % len(FRAMES[2]) + FRAMES[2])
            else:
                send(b'HTTP/1.0 401 Unauthorized\r\nContent-Length: 0\r\n\r\n')
        elif path.startswith('/echo'):                  # the request line and headers back, for the request test
            send(b'HTTP/1.0 200 OK\r\nContent-Type: text/plain\r\n\r\n' + data)
        else:
            send(b'HTTP/1.0 404 Not Found\r\nContent-Length: 0\r\n\r\n')
    except (BrokenPipeError, ConnectionResetError):
        pass
    finally:
        conn.close()


srv = socket.socket()
srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
srv.bind(('127.0.0.1', PORT))
srv.listen(16)
print('ready', flush=True)
while True:
    c, _ = srv.accept()
    threading.Thread(target=handle, args=(c,), daemon=True).start()
