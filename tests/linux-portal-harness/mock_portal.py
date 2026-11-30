#!/usr/bin/env python3
"""Minimal org.freedesktop.portal.ScreenCast mock D-Bus service for Linux CI/Docker tests."""

import os
import socket
import sys
import dbus
import dbus.service
import dbus.mainloop.glib
from gi.repository import GLib

PORTAL_BUS = "org.freedesktop.portal.Desktop"
PORTAL_PATH = "/org/freedesktop/portal/desktop"
SCREENCAST_IFACE = "org.freedesktop.portal.ScreenCast"
REQUEST_IFACE = "org.freedesktop.portal.Request"
SESSION_IFACE = "org.freedesktop.portal.Session"


class RequestObject(dbus.service.Object):
    @dbus.service.signal(REQUEST_IFACE, signature="ua{sv}")
    def Response(self, response, results):
        pass


class SessionObject(dbus.service.Object):
    @dbus.service.method(SESSION_IFACE, in_signature="", out_signature="")
    def Close(self):
        self.remove_from_connection()


class PortalObject(dbus.service.Object):
    def __init__(self, bus, node_id: int, pw_socket_path: str):
        super().__init__(bus, PORTAL_PATH)
        self.bus = bus
        self.node_id = node_id
        self.pw_socket_path = pw_socket_path
        self.sessions = {}

    def _sanitize_sender(self, sender: str) -> str:
        return sender.lstrip(":").replace(".", "_")

    @dbus.service.method(SCREENCAST_IFACE, in_signature="a{sv}", out_signature="o", sender_keyword="sender")
    def CreateSession(self, options, sender=None):
        handle_token = str(options.get("handle_token", "req"))
        session_token = str(options.get("session_handle_token", "sess"))
        s_seg = self._sanitize_sender(sender)
        req_path = f"/org/freedesktop/portal/desktop/request/{s_seg}/{handle_token}"
        sess_path = f"/org/freedesktop/portal/desktop/session/{s_seg}/{session_token}"
        req = RequestObject(self.bus, req_path)
        self.sessions[sess_path] = SessionObject(self.bus, sess_path)

        def emit():
            req.Response(dbus.UInt32(0), {"session_handle": dbus.String(sess_path)})
            req.remove_from_connection()
            return False

        GLib.idle_add(emit)
        return req_path

    @dbus.service.method(SCREENCAST_IFACE, in_signature="oa{sv}", out_signature="o", sender_keyword="sender")
    def SelectSources(self, session_handle, options, sender=None):
        handle_token = str(options.get("handle_token", "req"))
        s_seg = self._sanitize_sender(sender)
        req_path = f"/org/freedesktop/portal/desktop/request/{s_seg}/{handle_token}"
        req = RequestObject(self.bus, req_path)

        def emit():
            req.Response(dbus.UInt32(0), dbus.Dictionary({}, signature="sv"))
            req.remove_from_connection()
            return False

        GLib.idle_add(emit)
        return req_path

    @dbus.service.method(SCREENCAST_IFACE, in_signature="osa{sv}", out_signature="o", sender_keyword="sender")
    def Start(self, session_handle, parent_window, options, sender=None):
        handle_token = str(options.get("handle_token", "req"))
        s_seg = self._sanitize_sender(sender)
        req_path = f"/org/freedesktop/portal/desktop/request/{s_seg}/{handle_token}"
        req = RequestObject(self.bus, req_path)

        def emit():
            props = dbus.Dictionary(
                {
                    "position": dbus.Struct((dbus.Int32(0), dbus.Int32(0)), signature="ii"),
                    "size": dbus.Struct((dbus.Int32(640), dbus.Int32(480)), signature="ii"),
                    "source_type": dbus.UInt32(1),
                },
                signature="sv",
            )
            streams = dbus.Array(
                [dbus.Struct((dbus.UInt32(self.node_id), props), signature="ua{sv}")],
                signature="(ua{sv})",
            )
            results = dbus.Dictionary(
                {
                    "streams": streams,
                    "restore_token": dbus.String("mock-restore-token-001"),
                },
                signature="sv",
            )
            req.Response(dbus.UInt32(0), results)
            req.remove_from_connection()
            return False

        GLib.idle_add(emit)
        return req_path

    @dbus.service.method(SCREENCAST_IFACE, in_signature="oa{sv}", out_signature="h")
    def OpenPipeWireRemote(self, session_handle, options):
        sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        sock.connect(self.pw_socket_path)
        ufd = dbus.types.UnixFd(sock.fileno())
        sock.close()
        return ufd


def main():
    if len(sys.argv) < 3:
        sys.stderr.write("usage: mock_portal.py <pw_node_id> <pipewire_socket_path>\n")
        sys.exit(2)

    node_id = int(sys.argv[1])
    pw_sock = sys.argv[2]
    dbus.mainloop.glib.DBusGMainLoop(set_as_default=True)
    bus = dbus.SessionBus()
    _name = dbus.service.BusName(PORTAL_BUS, bus)
    _portal = PortalObject(bus, node_id, pw_sock)
    print(f"PORTAL_READY node={node_id}", flush=True)
    GLib.MainLoop().run()


if __name__ == "__main__":
    main()
