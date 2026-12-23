#!/bin/sh
# Makes the Linux packages from dist/linux-x64 (see README). Usage: installer/linux/build.sh 0.5.0
set -eu
version=${1:?Pass the version, for example 0.5.0}
root=$(CDPATH= cd -- "$(dirname -- "$0")/../.." && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
umask 022

# For any distribution: unpack and run install.sh.
folder=$work/paperwright-$version
mkdir "$folder"
cd "$root"
install -m 755 dist/linux-x64/Paperwright installer/linux/install.sh "$folder"
install -m 644 installer/linux/paperwright.desktop installer/linux/paperwright.png LICENSE THIRD-PARTY-NOTICES.md THIRD-PARTY-LICENSES.txt "$folder"
tar -C "$work" --owner=0 --group=0 --numeric-owner -czf "dist/paperwright-$version-linux-x64.tar.gz" "paperwright-$version"

# For Debian, Ubuntu, Mint and others with .deb packages.
deb=$work/deb
install -D -m 755 dist/linux-x64/Paperwright "$deb/usr/lib/paperwright/Paperwright"
install -D -m 644 installer/linux/paperwright.desktop "$deb/usr/share/applications/paperwright.desktop"
install -D -m 644 installer/linux/paperwright.png "$deb/usr/share/icons/hicolor/256x256/apps/paperwright.png"
install -D -m 644 LICENSE "$deb/usr/share/doc/paperwright/copyright"
install -m 644 THIRD-PARTY-NOTICES.md THIRD-PARTY-LICENSES.txt "$deb/usr/share/doc/paperwright/"
mkdir -p "$deb/usr/bin" "$deb/DEBIAN"
ln -s ../lib/paperwright/Paperwright "$deb/usr/bin/paperwright"
cat > "$deb/DEBIAN/control" <<CONTROL
Package: paperwright
Version: $version
Architecture: amd64
Maintainer: The Paperwright contributors <paperwright@example.invalid>
Installed-Size: $(du -sk "$deb/usr" | cut -f1)
Depends: libc6 (>= 2.27), libgcc-s1, libstdc++6, zlib1g, libssl3t64 | libssl3 | libssl1.1, libicu78 | libicu77 | libicu76 | libicu75 | libicu74 | libicu72 | libicu70 | libicu67, libfontconfig1, libx11-6, libice6, libsm6, libxext6, libxrandr2, libxi6, libxcursor1
Recommends: libcups2t64 | libcups2, libheif-plugin-libde265 | libheif1, libtiff6 | libtiff5, xdg-desktop-portal
Section: text
Priority: optional
Description: Sign, fill in, arrange and print PDF files
 Places a picture of your signature from a library you keep, writes text and
 dates, fills in forms, moves, turns, adds and removes pages, and prints.
CONTROL
dpkg-deb --root-owner-group -Zxz --build "$deb" "dist/paperwright_${version}_amd64.deb"
