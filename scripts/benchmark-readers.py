"""Synthetic local process benchmark. No cloud credentials or migration state."""
import argparse
import base64
import concurrent.futures
import http.client
import os
import pathlib
import secrets
import socket
import statistics
import subprocess
import tempfile
import time


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("rclone", type=pathlib.Path)
    parser.add_argument("--count", type=int, default=64)
    parser.add_argument("--parallel", type=int, default=4)
    args = parser.parse_args()
    with tempfile.TemporaryDirectory() as directory:
        root = pathlib.Path(directory)
        files = [(f"sample-{i}.bin", bytes([i % 256]) * 680) for i in range(args.count)]
        for name, data in files:
            (root / name).write_bytes(data)
        env = {k: v for k, v in os.environ.items() if not k.upper().startswith("RCLONE_")}
        command = [str(args.rclone.resolve()), "--config", "", "--ask-password=false"]
        def cat(item):
            name, data = item
            result = subprocess.check_output(command + ["cat", str(root / name),
                "--buffer-size", "0", "--multi-thread-streams", "0"], env=env)
            if result != data:
                raise ValueError("cat mismatch")
        with socket.socket() as sock:
            sock.bind(("127.0.0.1", 0))
            port = sock.getsockname()[1]
        password = secrets.token_hex(24)
        auth = base64.b64encode(("bench:" + password).encode()).decode()
        server = subprocess.Popen(command + ["serve", "http", str(root), "--addr",
            f"127.0.0.1:{port}", "--read-only", "--vfs-cache-mode", "off",
            "--buffer-size", "0"], env=dict(env, RCLONE_USER="bench", RCLONE_PASS=password),
            stderr=subprocess.PIPE)
        def fetch(item, authorized=True):
            name, data = item
            client = http.client.HTTPConnection("127.0.0.1", port, timeout=5)
            try:
                client.request("GET", "/" + name, headers={"Authorization": "Basic " + auth} if authorized else {})
                response = client.getresponse()
                if not authorized:
                    if response.status != 401:
                        raise ValueError("authentication required")
                elif response.status != 200 or response.read() != data:
                    raise ValueError("HTTP mismatch")
            finally:
                client.close()
        try:
            for _ in range(100):
                if server.poll() is not None:
                    raise RuntimeError(server.stderr.read().decode())
                try:
                    fetch(files[0], False)
                    break
                except ConnectionRefusedError:
                    time.sleep(.05)
            fetch(files[0])
            cat(files[0])
            with concurrent.futures.ThreadPoolExecutor(args.parallel) as pool:
                for reader in (cat, fetch):
                    times = []
                    for _ in range(3):
                        start = time.perf_counter()
                        list(pool.map(reader, files))
                        times.append(time.perf_counter() - start)
                    print(reader.__name__, "median seconds", round(statistics.median(times), 3),
                          "files/s", round(len(files) / statistics.median(times), 1))
        finally:
            server.terminate()
            server.wait(timeout=10)


if __name__ == "__main__":
    main()
