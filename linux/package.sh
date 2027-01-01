#!/usr/bin/env bash
set -euo pipefail
export LC_ALL=C
work=$(mktemp -d)
dest=$PWD/dist
root=$work/tree
app=$root/usr/lib/telesimple
url=https://github.com/kcorp404/TeleSimple
mkdir -p "$app" "$dest" "$root/usr/bin" "$root/usr/share/applications"
install -m755 native/wa-bridge/target/release/telesimple-wa "$app/"
install -m755 linux/telesimple.py "$app/"
install -m644 src/TeleSimple.App/Assets/Logo.png "$app/"
install -Dm644 "$app/Logo.png" "$root/usr/share/pixmaps/telesimple.png"
install -Dm644 LICENSE "$root/usr/share/licenses/telesimple/LICENSE"
install -m644 LICENSE-NOTICE.txt linux/README.md "$root/usr/share/licenses/telesimple/"
ln -s ../lib/telesimple/telesimple.py "$root/usr/bin/telesimple"
cat > "$root/usr/share/applications/telesimple.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=TeleSimple
Comment=Experimental WhatsApp text client
Exec=telesimple
Icon=telesimple
Terminal=false
Categories=Network;InstantMessaging;
EOF
desktop-file-validate "$root/usr/share/applications/telesimple.desktop"
folder=TeleSimple-0.1.0-linux-x86_64
mkdir "$work/$folder"
cp "$app"/* LICENSE LICENSE-NOTICE.txt linux/README.md "$work/$folder/"
tar --owner=0 --group=0 -C "$work" -czf "$dest/$folder.tar.gz" "$folder"
cp -a "$root" "$work/deb"
mkdir "$work/deb/DEBIAN"
cat > "$work/deb/DEBIAN/control" <<EOF
Package: telesimple
Version: 0.1.0
Architecture: amd64
Maintainer: K-CORP <kcorp404@users.noreply.github.com>
Section: net
Priority: optional
Homepage: $url
Depends: libc6 (>= 2.39), libgcc-s1, ca-certificates, python3 (>= 3.10), python3-gi, gir1.2-gtk-3.0, python3-qrcode
Description: Unofficial WhatsApp text messaging preview for Linux
 An experimental GTK client with a Rust linked-device bridge.
EOF
deb="$dest/telesimple_0.1.0_amd64.deb"
dpkg-deb --root-owner-group --build "$work/deb" "$deb"
dpkg-deb --extract "$deb" "$work/test"
cmp "$app/telesimple-wa" "$work/test/usr/lib/telesimple/telesimple-wa"
xvfb-run -a "$work/test/usr/bin/telesimple" --self-test
cat > "$work/telesimple.spec" <<EOF
Name: telesimple
Version: 0.1.0
Release: 1
Summary: Unofficial WhatsApp text messaging preview
License: MIT
URL: $url
Requires: glibc >= 2.39, ca-certificates, python3 >= 3.10, gtk3, python3-gobject, python3-qrcode
%description
An experimental GTK client with a Rust linked-device bridge.
%install
mkdir -p "%{buildroot}"
cp -a "$root/usr" "%{buildroot}/"
%files
/usr/bin/telesimple
/usr/lib/telesimple
/usr/share/applications/telesimple.desktop
/usr/share/pixmaps/telesimple.png
/usr/share/licenses/telesimple
EOF
rpmbuild -bb --define "_topdir $work/rpm" --define '_build_id_links none' "$work/telesimple.spec"
rpmfile=telesimple-0.1.0-1.x86_64.rpm
cp "$work/rpm/RPMS/x86_64/$rpmfile" "$dest/"
rpm -K "$dest/$rpmfile"
(
  cd "$root"
  cat > .PKGINFO <<EOF
pkgname = telesimple
pkgbase = telesimple
pkgver = 0.1.0-1
pkgdesc = Unofficial WhatsApp text messaging preview
url = $url
builddate = $(date +%s)
packager = K-CORP <kcorp404@users.noreply.github.com>
size = $(du -sb usr | cut -f1)
arch = x86_64
license = MIT
depend = glibc>=2.39
depend = gcc-libs
depend = ca-certificates
depend = gtk3
depend = python-gobject
depend = python-qrcode
EOF
  bsdtar --uid 0 --gid 0 --format=mtree --options='!all,use-set,type,uid,gid,mode,time,size,md5,sha256,link' -cf - .PKGINFO usr | gzip -n > .MTREE
  pkg="$dest/telesimple-0.1.0-1-x86_64.pkg.tar.zst"
  bsdtar --uid 0 --gid 0 --zstd -cf "$pkg" .PKGINFO .MTREE usr
  bsdtar -xOf "$pkg" usr/lib/telesimple/telesimple-wa | cmp - usr/lib/telesimple/telesimple-wa
  bsdtar -xOf "$pkg" .MTREE | gzip -t
)
(cd "$dest" && sha256sum *.deb *.rpm *.pkg.tar.zst *.tar.gz > SHA256SUMS-linux.txt)
