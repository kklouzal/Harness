#!/usr/bin/env python3
"""A real toolkit client for input tests: one focused GTK3 text view. Writes its whole contents to the
file named by argv[1] after every change, and creates argv[1] + ".ready" once it has keyboard focus.
Works on X11 and Wayland, and needs no window manager on X11 because it takes focus itself."""
import gi
import os
import sys

gi.require_version("Gdk", "3.0")
gi.require_version("Gtk", "3.0")
from gi.repository import Gdk, GLib, Gtk  # noqa: E402

path = sys.argv[1]
window = Gtk.Window(title="harness-input-test")
window.set_default_size(800, 500)
view = Gtk.TextView()
# Scrolled, so a large paste does not grow the window past what a surface can hold.
scroller = Gtk.ScrolledWindow()
scroller.add(view)
window.add(scroller)
buffer = view.get_buffer()
dirty = [False]


def flush():
    dirty[0] = False
    start, end = buffer.get_bounds()
    temporary = path + ".tmp"
    with open(temporary, "w", encoding="utf-8", newline="") as out:
        out.write(buffer.get_text(start, end, True))
    os.replace(temporary, path)
    return False


def changed(_):
    if not dirty[0]:
        dirty[0] = True
        GLib.idle_add(flush, priority=GLib.PRIORITY_LOW)


def focused(*_):
    open(path + ".ready", "w").close()
    return False


buffer.connect("changed", changed)
view.connect("focus-in-event", focused)
window.connect("destroy", Gtk.main_quit)
window.show_all()
view.grab_focus()
window.present()


def take_focus_without_window_manager():
    display = Gdk.Display.get_default()
    if type(display).__name__.startswith("X11"):
        window.get_window().focus(Gdk.CURRENT_TIME)
    return False


GLib.timeout_add(100, take_focus_without_window_manager)
Gtk.main()
