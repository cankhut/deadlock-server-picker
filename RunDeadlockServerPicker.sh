#!/bin/bash

# Starts Deadlock Server Picker, for when double-clicking the app does not start it (an archive
# tool that dropped its "this is a program" mark). Nothing here needs your password: the app
# asks for it once, in your desktop's own password window, so this terminal can be closed as
# soon as the app is open.
# DO NOT start the app with `sudo ./DeadlockServerPicker`: running the whole app as root keeps
# `xdg-open` from reaching your desktop session, so links would not open

cd "$(dirname "$0")" || exit 1

chmod +x DeadlockServerPicker

# Started on its own, so closing this terminal does not close the app
nohup ./DeadlockServerPicker >/dev/null 2>&1 &
