"""Carries a Unix socket's connections to a TCP address, so that a container reaches one service of the host and no other."""
import socket
import sys
import threading

path, host, port = sys.argv[1], sys.argv[2], int(sys.argv[3])


def carry(source, target):
    try:
        while data := source.recv(65536):
            target.sendall(data)
    except OSError:
        pass
    finally:
        try:
            target.shutdown(socket.SHUT_WR)
        except OSError:
            pass


listener = socket.socket(socket.AF_UNIX)
listener.bind(path)
listener.listen(16)
while True:
    near, _ = listener.accept()
    far = socket.create_connection((host, port))
    threading.Thread(target=carry, args=(near, far), daemon=True).start()
    threading.Thread(target=carry, args=(far, near), daemon=True).start()
