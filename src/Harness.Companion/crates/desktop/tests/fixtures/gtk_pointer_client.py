#!/usr/bin/env python3
"""A real toolkit client for capture and pointer tests: a fullscreen GTK3 surface painted in known colors,
left half red and right half blue. A left click turns the left half green, a second back to red. Every
button press and scroll is appended to the file named by argv[1], in surface coordinates, which for a
fullscreen surface are display coordinates. argv[1] + ".ready" appears once the surface is on screen."""
import gi
import os
import sys

gi.require_version("Gdk", "3.0")
gi.require_version("Gtk", "3.0")
from gi.repository import Gdk, Gtk  # noqa: E402

path = sys.argv[1]
log = open(path, "a", buffering=1, encoding="utf-8")
state = {"left_green": False}
CSS = b"""
#left { background-color: rgb(200, 30, 40); }
#left.green { background-color: rgb(40, 200, 60); }
#right { background-color: rgb(30, 60, 210); }
"""

window = Gtk.Window(title="harness-pointer-test")
window.add_events(Gdk.EventMask.BUTTON_PRESS_MASK | Gdk.EventMask.BUTTON_RELEASE_MASK | Gdk.EventMask.SCROLL_MASK | Gdk.EventMask.SMOOTH_SCROLL_MASK | Gdk.EventMask.POINTER_MOTION_MASK)
provider = Gtk.CssProvider()
provider.load_from_data(CSS)
Gtk.StyleContext.add_provider_for_screen(Gdk.Screen.get_default(), provider, Gtk.STYLE_PROVIDER_PRIORITY_APPLICATION)
halves = Gtk.Box(homogeneous=True)
left, right = Gtk.Box(name="left"), Gtk.Box(name="right")
halves.pack_start(left, True, True, 0)
halves.pack_start(right, True, True, 0)
window.add(halves)


def mapped(widget, _):
    # Connecting to "draw" would need the cairo bindings. The test waits for the colors itself, so
    # being on screen is all this has to say.
    log.write(f"size {widget.get_allocated_width()} {widget.get_allocated_height()}\n")
    open(path + ".ready", "w").close()
    return False


def pressed(_, event):
    log.write(f"press {event.button} {round(event.x)} {round(event.y)}\n")
    if event.button == 1:
        state["left_green"] = not state["left_green"]
        context = left.get_style_context()
        (context.add_class if state["left_green"] else context.remove_class)("green")
    return True


def released(_, event):
    log.write(f"release {event.button} {round(event.x)} {round(event.y)}\n")
    return True


def moved(_, event):
    log.write(f"motion {round(event.x)} {round(event.y)}\n")
    return False


def scrolled(_, event):
    if event.direction == Gdk.ScrollDirection.SMOOTH:
        _, dx, dy = event.get_scroll_deltas()
        log.write(f"scroll {dx:g} {dy:g}\n")
    else:
        log.write(f"scroll-step {event.direction.value_nick}\n")
    return True


window.connect("map-event", mapped)
window.connect("button-press-event", pressed)
window.connect("button-release-event", released)
window.connect("motion-notify-event", moved)
window.connect("scroll-event", scrolled)
window.connect("destroy", Gtk.main_quit)
window.fullscreen()
window.show_all()
Gtk.main()
