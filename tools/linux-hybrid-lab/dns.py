"""Локальный DNS для проверки пути UDP в лабораторной сети."""

import socket
import struct
import sys

ADDRESS = "198.51.100.1"
QUESTION = b"\x03lab\x07example\x00\x00\x01\x00\x01"
ANSWER = b"\xc0\x0c\x00\x01\x00\x01\x00\x00\x00\x3c\x00\x04" + socket.inet_aton(ADDRESS)


def serve():
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as sock:
        sock.bind((ADDRESS, 53))
        while True:
            data, peer = sock.recvfrom(512)
            if data[12:] == QUESTION:
                reply = data[:2] + b"\x81\x80\x00\x01\x00\x01\x00\x00\x00\x00"
                sock.sendto(reply + QUESTION + ANSWER, peer)


def query(server):
    header = b"\x19\x60\x01\x00\x00\x01\x00\x00\x00\x00\x00\x00"
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as sock:
        sock.settimeout(3)
        sock.connect((server, 53))
        sock.sendall(header + QUESTION)
        reply = sock.recv(512)
        if len(reply) < 12 + len(QUESTION) + len(ANSWER):
            raise SystemExit("Truncated DNS reply")

        transaction, flags, questions, answers, authority, additional = struct.unpack("!6H", reply[:12])
        if (transaction != 0x1960 or flags & 0x800F != 0x8000
                or (questions, answers, authority, additional) != (1, 1, 0, 0)):
            raise SystemExit("Unexpected DNS response header")

        record_type, record_class, _, size = struct.unpack("!HHIH", reply[-14:-4])
        if (record_type, record_class, size) != (1, 1, 4) or reply[-4:] != socket.inet_aton(ADDRESS):
            raise SystemExit("Unexpected DNS answer")
        print("lab.example A " + ADDRESS)


if __name__ == "__main__":
    if sys.argv[1:] == ["serve"]:
        serve()
    elif len(sys.argv) == 3 and sys.argv[1] == "query":
        query(sys.argv[2])
    else:
        raise SystemExit("Usage: dns.py serve | query SERVER")
