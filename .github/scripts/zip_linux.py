"""Zips the Linux build so the app keeps its "this is a program" mark.

Compress-Archive on the Windows runner writes no Linux permissions, so after extracting,
double-clicking the app did nothing and people needed the launch script to start it.
Each entry here is marked as made on Unix with its mode set, which unzip and the file
managers' archive tools restore.

usage: zip_linux.py <publish folder> <launch script> <zip to write>
"""

import os
import sys
import time
import zipfile

EXECUTABLE = 0o755
READ_ONLY = 0o644
REGULAR_FILE = 0o100000
UNIX = 3


def add(archive, source, name, mode):
    info = zipfile.ZipInfo(name, date_time=time.localtime(os.path.getmtime(source))[:6])
    info.create_system = UNIX
    info.external_attr = (REGULAR_FILE | mode) << 16
    info.compress_type = zipfile.ZIP_DEFLATED

    with open(source, "rb") as file:
        archive.writestr(info, file.read())


def main():
    publish, script, target = sys.argv[1:4]

    app = os.path.join(publish, "DeadlockServerPicker")
    libraries = sorted(name for name in os.listdir(publish) if name.endswith(".so"))

    with zipfile.ZipFile(target, "w", zipfile.ZIP_DEFLATED) as archive:
        add(archive, app, "DeadlockServerPicker", EXECUTABLE)

        for name in libraries:
            add(archive, os.path.join(publish, name), name, READ_ONLY)

        add(archive, script, os.path.basename(script), EXECUTABLE)

    print(f"{target}: DeadlockServerPicker, {', '.join(libraries)}, {os.path.basename(script)}")


if __name__ == "__main__":
    main()
