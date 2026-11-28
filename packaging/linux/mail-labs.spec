# Fedora, RHEL, openSUSE: the prebuilt, self-contained build from the GitHub release, repackaged.
Name:           mail-labs
Version:        %{appver}
Release:        1%{?dist}
Summary:        Mail, contacts and calendar
License:        Proprietary
URL:            https://github.com/limburatorul/mail-labs
Source0:        mail-labs-%{version}-linux-x64.tar.gz
ExclusiveArch:  x86_64
# .NET is inside the package; only the system libraries it calls are required.
AutoReqProv:    no
Requires:       webkit2gtk4.1 gtk3 libsecret libnotify libicu openssl-libs xdg-utils fontconfig
%global debug_package %{nil}
%global __strip /bin/true

%description
Mail Labs: IMAP, POP and SMTP accounts, conversations, filters, an adaptive spam filter, snooze, send later,
contacts and a calendar. Imports from Thunderbird.

%prep
%setup -q -c

%install
mkdir -p %{buildroot}/opt/mail-labs %{buildroot}%{_bindir}
cp -a mail-labs/. %{buildroot}/opt/mail-labs/
chmod 755 %{buildroot}/opt/mail-labs/mail-labs
ln -s /opt/mail-labs/mail-labs %{buildroot}%{_bindir}/mail-labs
install -Dm644 mail-labs/mail-labs.desktop %{buildroot}%{_datadir}/applications/mail-labs.desktop
install -Dm644 mail-labs/mail-labs.png %{buildroot}%{_datadir}/icons/hicolor/256x256/apps/mail-labs.png

%files
/opt/mail-labs
%{_bindir}/mail-labs
%{_datadir}/applications/mail-labs.desktop
%{_datadir}/icons/hicolor/256x256/apps/mail-labs.png
