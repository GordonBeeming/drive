#!/usr/bin/env python3
"""Runs a command with dataless-file materialisation switched on for its process tree.

A shell started by some automation tools disables materialisation, so opening a File Provider placeholder
from it fails with EDEADLK ("Resource deadlock avoided") instead of downloading the file. Turning the
process policy back on makes the open behave the way it does for any app the user starts.

usage: macos-materialize-exec.py <command> [args...]
"""
import ctypes
import os
import sys

IOPOL_TYPE_VFS_MATERIALIZE_DATALESS_FILES = 3
IOPOL_SCOPE_PROCESS = 0
IOPOL_MATERIALIZE_DATALESS_FILES_ON = 2

if len(sys.argv) < 2:
    sys.stderr.write("usage: macos-materialize-exec.py <command> [args...]\n")
    sys.exit(64)

libc = ctypes.CDLL(None, use_errno=True)
if libc.setiopolicy_np(IOPOL_TYPE_VFS_MATERIALIZE_DATALESS_FILES, IOPOL_SCOPE_PROCESS, IOPOL_MATERIALIZE_DATALESS_FILES_ON) != 0:
    sys.stderr.write("setiopolicy_np failed, errno=%d\n" % ctypes.get_errno())
    sys.exit(70)

os.execvp(sys.argv[1], sys.argv[1:])
