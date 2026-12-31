#!/bin/sh
# Versions up to 2.0.0 had separate app and command line folders. RPM leaves them behind empty.
rmdir /opt/openza-tasks/desktop /opt/openza-tasks/cli 2>/dev/null || true
