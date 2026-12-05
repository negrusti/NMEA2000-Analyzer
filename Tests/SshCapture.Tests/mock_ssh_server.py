"""Local-only SSH integration fixture. Requires paramiko; never connects to a CAN bus."""
import shlex
import socket
import threading
import time
import paramiko

key = paramiko.RSAKey.generate(2048)


class Server(paramiko.ServerInterface):
    def __init__(self):
        self.capture = None
        self.transport = None
        self.username = None

    def check_auth_password(self, username, password):
        self.username = username
        return paramiko.AUTH_SUCCESSFUL if username in ("tester", "sudoer", "sudofail", "sudoreject", "nopasswd") and password == "test-password" else paramiko.AUTH_FAILED

    def get_allowed_auths(self, username):
        return "password"

    def check_channel_request(self, kind, chanid):
        return paramiko.OPEN_SUCCEEDED if kind == "session" else paramiko.OPEN_FAILED_ADMINISTRATIVELY_PROHIBITED

    def check_channel_exec_request(self, channel, command):
        threading.Thread(target=self.execute, args=(channel, command.decode()), daemon=True).start()
        return True

    def execute(self, channel, command):
        try:
            args = shlex.split(command)
            if args == ["id", "-u"]:
                channel.sendall(b"0\n" if self.username == "tester" else b"1000\n")
                channel.send_exit_status(0)
                channel.close()
                return
            if args[0] == "exec":
                args = args[1:]
            if self.username != "tester":
                assert args[:5] == ["sudo", "-S", "-p", "[NMEA2000_SUDO_PASSWORD]", "--"], args
                args = args[5:]
                if self.username != "nopasswd":
                    # Split the prompt to test detection across SSH packet boundaries.
                    channel.send_stderr(b"[NMEA2000_SU")
                    time.sleep(0.01)
                    channel.send_stderr(b"DO_PASSWORD]")
                    password = b""
                    while not password.endswith(b"\n"):
                        password += channel.recv(1024)
                    assert password == b"test-password\n", "sudo password must arrive on stdin"
                    if self.username == "sudoreject":
                        channel.send_stderr(b"Sorry, try again.\n[NMEA2000_SUDO_PASSWORD]")
                        assert channel.recv(1024) == b"", "Rejected password must not be sent again"
                        channel.send_stderr(b"sudo: 1 incorrect password attempt\n")
                        channel.send_exit_status(1)
                        channel.close()
                        return
                if self.username == "sudofail":
                    channel.send_stderr(b"sudo: user is not in the sudoers file\n")
                    channel.send_exit_status(1)
                    channel.close()
                    return
            if args[0] == "cansend":
                if args[1] == "protocol0":
                    message = paramiko.Message()
                    message.add_byte(b"\x01")
                    message.add_int(2)
                    message.add_string("Test server command-channel protocol rejection")
                    message.add_string("en")
                    self.transport._send_message(message)
                    time.sleep(0.05)
                    self.transport.close()
                    return
                if self.username == "nopasswd":
                    # A fast passwordless command does not consume stdin. Model an SSH server
                    # rejecting late data for that completed command instead of silently ignoring it.
                    channel.settimeout(0.05)
                    try:
                        unexpected = channel.recv(1024)
                    except socket.timeout:
                        unexpected = b""
                    if unexpected:
                        message = paramiko.Message()
                        message.add_byte(b"\x01")  # SSH_MSG_DISCONNECT
                        message.add_int(2)  # SSH_DISCONNECT_PROTOCOL_ERROR
                        message.add_string("Received data for a closed command channel")
                        message.add_string("en")
                        self.transport._send_message(message)
                        time.sleep(0.05)
                        self.transport.close()
                        return
                if args[1] == "nosend0":
                    channel.send_stderr(b"cansend: not found\n")
                    channel.send_exit_status(127)
                else:
                    if self.capture and not self.capture.closed:
                        self.capture.sendall(f"(1770000000.123457) {args[1]} {args[2]}\n".encode())
                    channel.send_exit_status(0)
                channel.close()
                return
            assert args[:2] == ["candump", "-L"], args
            iface = args[2]
            if iface == "rekey0":
                self.transport.packetizer.REKEY_BYTES = 65536
                self.transport.packetizer.REKEY_PACKETS = 1000000
            self.capture = channel
            if iface in ("missing0", "invalid0"):
                message = "candump: not found\n" if iface == "missing0" else "bind: No such device\n"
                channel.send_stderr(message.encode())
                channel.send_exit_status(127 if iface == "missing0" else 1)
                channel.close()
                return
            first = f"(1770000000.123456) {iface} 09F11223#0102030405060708\n".encode()
            if iface == "quiet0":
                while not channel.closed and self.transport.is_active():
                    time.sleep(0.02)
                return
            channel.sendall(first[:19])
            time.sleep(0.03)
            channel.sendall(first[19:])
            if iface == "slow0":
                while not channel.closed and self.transport.is_active():
                    time.sleep(0.02)
                return
            extra = (f"(1770000000.123457) {iface} 09F01423#000A010203040506\n"
                     f"(1770000000.123458) {iface} 09F01423#010708090AFFFFFF").encode()
            channel.sendall(extra)
            if iface == "finite0":
                channel.send_exit_status(0)
                channel.close()
                return
            channel.sendall(b"\n")
            if iface == "drop0":
                time.sleep(0.1)
                self.transport.close()
                return
            if iface == "bulk0":
                channel.sendall(first * 5000)
            elif iface in ("long0", "rekey0"):
                for _ in range(120):
                    channel.sendall(first * 1000)
                    time.sleep(0.01)
                channel.send_exit_status(0)
                channel.close()
            elif iface == "requests0":
                while not channel.closed and self.transport.is_active():
                    channel.sendall(first * 16)
                    time.sleep(0.01)
            else:
                while not channel.closed and self.transport.is_active():
                    time.sleep(0.05)
                    channel.sendall(first)
        except (OSError, EOFError):
            pass


def handle(connection):
    transport = paramiko.Transport(connection)
    transport.add_server_key(key)
    server = Server()
    server.transport = transport
    try:
        transport.start_server(server=server)
        channels = []
        while transport.is_active():
            channel = transport.accept(0.2)
            if channel is not None:
                channels.append(channel)
    except (paramiko.SSHException, EOFError, OSError):
        pass
    finally:
        transport.close()


listener = socket.socket()
listener.bind(("127.0.0.1", 0))
listener.listen()
print(listener.getsockname()[1], flush=True)
while True:
    connection, _ = listener.accept()
    threading.Thread(target=handle, args=(connection,), daemon=True).start()
