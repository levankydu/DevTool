#!/bin/sh
# Registers Pathway Dev Tool with the Linux desktop: an entry in the application menu / Activities search, the app icon,
# and the dock / taskbar icon of the running window.
#
# Why this exists: a self-contained .NET executable is a plain ELF file. File managers (Ubuntu Files, Dolphin, ...) often do
# not launch such a file on double-click, and a bare ELF has no icon of its own. A .desktop entry fixes both.
#
# Usage (run it from the folder that holds PathwayDevTool):
#   sh install.sh               install for the current user (no root needed)
#   sh install.sh --desktop     also put a launcher on the Desktop
#   sh install.sh --uninstall   remove everything this script created
#
# Run it again after moving the folder: the entry stores the absolute path of PathwayDevTool.

set -eu

APP_ID="pathway-dev-tool"
APP_NAME="Pathway Dev Tool"
BIN_NAME="PathwayDevTool"

here="$(cd "$(dirname "$0")" && pwd -P)"
data_home="${XDG_DATA_HOME:-$HOME/.local/share}"
apps_dir="$data_home/applications"
icon_dir="$data_home/icons/hicolor/256x256/apps"
desktop_file="$apps_dir/$APP_ID.desktop"
icon_file="$icon_dir/$APP_ID.png"

desktop_dir="$HOME/Desktop"
if command -v xdg-user-dir >/dev/null 2>&1; then
    desktop_dir="$(xdg-user-dir DESKTOP 2>/dev/null || echo "$HOME/Desktop")"
fi
desktop_copy="$desktop_dir/$APP_ID.desktop"

refresh_caches() {
    if command -v update-desktop-database >/dev/null 2>&1; then
        update-desktop-database "$apps_dir" >/dev/null 2>&1 || true
    fi
    if command -v gtk-update-icon-cache >/dev/null 2>&1; then
        gtk-update-icon-cache -q -f -t "$data_home/icons/hicolor" >/dev/null 2>&1 || true
    fi
}

want_desktop=0
for arg in "$@"; do
    case "$arg" in
        --uninstall)
            rm -f "$desktop_file" "$icon_file" "$desktop_copy"
            refresh_caches
            echo "Removed the $APP_NAME launcher and icon."
            exit 0
            ;;
        --desktop) want_desktop=1 ;;
        -h|--help)
            sed -n '2,15p' "$0" | sed 's/^# \{0,1\}//'
            exit 0
            ;;
        *)
            echo "Unknown option: $arg (use --desktop, --uninstall or --help)" >&2
            exit 2
            ;;
    esac
done

if [ ! -f "$here/$BIN_NAME" ]; then
    echo "Cannot find $BIN_NAME next to install.sh ($here). Run the script from the publish folder." >&2
    exit 1
fi
if [ ! -f "$here/$APP_ID.png" ]; then
    echo "Cannot find $APP_ID.png next to install.sh ($here)." >&2
    exit 1
fi

# The Exec line is written between double quotes; these characters would need escaping there, so refuse them.
case "$here" in
    *[\"\`\$\\%]*)
        echo "The folder path contains one of  \" \` \$ \\ %  which a .desktop file cannot hold safely:" >&2
        echo "  $here" >&2
        echo "Move the folder to a path without them and run install.sh again." >&2
        exit 1
        ;;
esac

# Copying from Windows (OneDrive, zip, USB stick) drops the executable bit.
chmod +x "$here/$BIN_NAME"

# The native libraries are loaded from the folder of the executable; without them the window never opens.
for lib in libSkiaSharp.so libHarfBuzzSharp.so; do
    if [ ! -f "$here/$lib" ]; then
        echo "Warning: $lib is missing next to $BIN_NAME; the app will not start without it." >&2
    fi
done

mkdir -p "$apps_dir" "$icon_dir"
cp -f "$here/$APP_ID.png" "$icon_file"

# StartupWMClass is the window class Avalonia sets (the entry assembly name): it ties the running window to this launcher,
# so the dock / taskbar shows the icon and groups the window under it.
cat > "$desktop_file" <<EOF
[Desktop Entry]
Type=Application
Version=1.0
Name=$APP_NAME
GenericName=Microservice launcher
Comment=Start, stop and monitor the Pathway microservices
Exec="$here/$BIN_NAME"
Icon=$icon_file
Terminal=false
Categories=Development;
StartupNotify=true
StartupWMClass=$BIN_NAME
EOF
chmod 644 "$desktop_file"

refresh_caches

echo "Installed: $desktop_file"
echo "Icon:      $icon_file"

if [ "$want_desktop" -eq 1 ]; then
    if [ -d "$desktop_dir" ]; then
        cp -f "$desktop_file" "$desktop_copy"
        chmod +x "$desktop_copy"
        # GNOME shows an untrusted launcher as a plain file until it is marked trusted ("Allow Launching").
        if command -v gio >/dev/null 2>&1; then
            gio set "$desktop_copy" metadata::trusted true >/dev/null 2>&1 || true
        fi
        echo "Desktop:   $desktop_copy (if it still shows a gear icon, right-click it and choose Allow Launching)"
    else
        echo "No Desktop folder found at $desktop_dir; skipped --desktop." >&2
    fi
fi

echo
echo "Open \"$APP_NAME\" from the Activities / application menu, or run:  gtk-launch $APP_ID"
echo "If it does not open, start it from a terminal to see the error:  \"$here/$BIN_NAME\""
