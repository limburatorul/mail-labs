#!/bin/sh
# Builds one Linux package from the published tarball, on the distribution it is for.
#   build-packages.sh tarball|deb|rpm|arch <version> <dir with mail-labs-<version>-linux-x64.tar.gz and this folder's files>
set -eu
kind=$1; v=$2; dir=$3
cd "$dir"
tarball="mail-labs-$v-linux-x64.tar.gz"
case "$kind" in
tarball)
    # tar on Windows can't mark the program executable: unpack, mark it, pack again.
    rm -rf fix && mkdir fix && tar -xzf "$tarball" -C fix
    chmod 755 fix/mail-labs/mail-labs
    tar -czf "$tarball" -C fix mail-labs --owner=0 --group=0
    rm -rf fix
    ;;
deb)
    rm -rf deb && mkdir -p deb/DEBIAN deb/opt deb/usr/bin deb/usr/share/applications deb/usr/share/icons/hicolor/256x256/apps
    tar -xzf "$tarball" -C deb/opt
    chmod 755 deb/opt/mail-labs/mail-labs
    ln -s /opt/mail-labs/mail-labs deb/usr/bin/mail-labs
    cp deb/opt/mail-labs/mail-labs.desktop deb/usr/share/applications/
    cp deb/opt/mail-labs/mail-labs.png deb/usr/share/icons/hicolor/256x256/apps/
    cat > deb/DEBIAN/control <<CONTROL
Package: mail-labs
Version: $v
Architecture: amd64
Maintainer: Protagonist Labs
Section: mail
Priority: optional
Homepage: https://github.com/limburatorul/mail-labs
Depends: libwebkit2gtk-4.1-0, libgtk-3-0t64 | libgtk-3-0, libsecret-1-0, libnotify-bin, libicu74 | libicu76 | libicu72 | libicu70, libssl3t64 | libssl3, xdg-utils, fontconfig
Description: Mail, contacts and calendar
 IMAP, POP and SMTP accounts, conversations, filters, an adaptive spam filter,
 snooze, send later, contacts and a calendar. Imports from Thunderbird.
CONTROL
    dpkg-deb --root-owner-group --build deb "mail-labs_${v}_amd64.deb"
    ;;
rpm)
    top="$PWD/rpmbuild"
    rm -rf "$top" && mkdir -p "$top/SOURCES" "$top/SPECS"
    cp "$tarball" "$top/SOURCES/"
    cp mail-labs.spec "$top/SPECS/"
    rpmbuild -bb --define "_topdir $top" --define "appver $v" "$top/SPECS/mail-labs.spec"
    cp "$top"/RPMS/x86_64/mail-labs-*.rpm .
    ;;
arch)
    rm -rf arch && mkdir arch && cp PKGBUILD "$tarball" arch/
    cd arch
    sed -i "s/^pkgver=.*/pkgver=$v/" PKGBUILD
    # Built from the tarball beside it, not downloaded: the release doesn't exist yet when this runs.
    sed -i "s|^source=.*|source=(\"$tarball\")|" PKGBUILD
    makepkg -f --noconfirm --nodeps
    cp ./*.pkg.tar.zst ..
    ;;
esac
