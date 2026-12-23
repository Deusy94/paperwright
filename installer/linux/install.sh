#!/bin/sh
# Installs Paperwright for the current user, without administrator rights. "./install.sh remove" takes it away again.
set -eu
here=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
data=${XDG_DATA_HOME:-$HOME/.local/share}
app=$data/paperwright
bin=$HOME/.local/bin
desktop=$data/applications/paperwright.desktop
icon=$data/icons/hicolor/256x256/apps/paperwright.png

if [ "${1:-}" = remove ]; then
    rm -f "$app/Paperwright" "$app/LICENSE" "$app/THIRD-PARTY-NOTICES.md" "$app/THIRD-PARTY-LICENSES.txt" "$bin/paperwright" "$desktop" "$icon"
    rmdir "$app" 2>/dev/null || true
    echo "Paperwright was removed. Your images are still in ${XDG_CONFIG_HOME:-$HOME/.config}/Paperwright."
    exit
fi

mkdir -p "$app" "$bin" "$(dirname "$desktop")" "$(dirname "$icon")"
cp "$here/LICENSE" "$here/THIRD-PARTY-NOTICES.md" "$here/THIRD-PARTY-LICENSES.txt" "$app/"
# Beside it and then swapped, so this also works while Paperwright is running.
cp "$here/Paperwright" "$app/Paperwright.new"
chmod 755 "$app/Paperwright.new"
mv "$app/Paperwright.new" "$app/Paperwright"
ln -sf "$app/Paperwright" "$bin/paperwright"
cp "$here/paperwright.png" "$icon"
sed "s|^Exec=.*|Exec=\"$app/Paperwright\" %f|" "$here/paperwright.desktop" > "$desktop"
update-desktop-database "$data/applications" 2>/dev/null || true
echo "Paperwright is installed. Find it in your applications menu, or run: $bin/paperwright"
