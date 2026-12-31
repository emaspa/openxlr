# The publish output is prebuilt .NET; its bundled native libraries must
# not be stripped, scanned for shared-library deps, or given debuginfo.
%global debug_package %{nil}
%global __strip /usr/bin/true
%global _build_id_links none
# Nothing is stripped (above), so DeepFilterNet's Rust library is built
# without the full debug information Fedora's RUSTFLAGS ask for, which
# would make the native helper several times its size.
%global rustflags_debuginfo 0
# DeepFilterNet's version and model; native/Makefile checks the model
# against its SHA-256.
%global deepfilter_version 0.5.6

Name:           openxlr
Version: 0.9.12
Release:        1%{?dist}
Summary:        Linux Wave Link replacement for Elgato XLR interfaces and Wave microphones
# OpenXLR is GPL-3.0-only. The native helper links RNNoise (BSD-3-Clause),
# Signalsmith Stretch and Signalsmith Linear (MIT), libDF and the
# DeepFilterNet 3 model (MIT OR Apache-2.0) and the Rust
# crates DeepFilterNet is built from: most give a choice of MIT or
# Apache-2.0, some are MIT only, prost is Apache-2.0, and the memchr and
# regex families offer Unlicense OR MIT. `cargo metadata --filter-platform
# x86_64-unknown-linux-gnu` in native/deepfilter lists every crate. The
# soundboard's starter sounds are CC0-1.0, each credited in their CREDITS.
# The Windows plugin host links the MinGW-w64 runtime and winpthreads
# statically (MIT, BSD-3-Clause and similar permissive notices), all in its
# NOTICE.
License:        GPL-3.0-only AND BSD-3-Clause AND MIT AND Apache-2.0 AND (MIT OR Apache-2.0) AND (Unlicense OR MIT) AND CC0-1.0 AND OFL-1.1
URL:            https://github.com/emaspa/openxlr
Source0:        %{name}-%{version}.tar.gz
Source1:        https://raw.githubusercontent.com/Rikorose/DeepFilterNet/v%{deepfilter_version}/models/DeepFilterNet3_onnx.tar.gz#/DeepFilterNet3_onnx-%{deepfilter_version}.tar.gz
ExclusiveArch:  x86_64

BuildRequires:  dotnet-sdk-10.0
BuildRequires:  systemd-rpm-macros
BuildRequires:  python3
# The optional LV2 host is a small C program built beside the daemon. Its
# libraries are already runtime dependencies below; only the headers are new.
BuildRequires:  gcc
BuildRequires:  gcc-c++
BuildRequires:  make
BuildRequires:  pkgconf-pkg-config
BuildRequires:  pipewire-devel
BuildRequires:  lilv-devel
BuildRequires:  lv2-devel
BuildRequires:  libX11-devel
BuildRequires:  libsndfile-devel
# DeepFilterNet's noise removal is a Rust library linked into the helper.
# Its crates come from crates.io during the build (COPR builds have the
# network for the NuGet restore as well); Cargo.lock pins every one.
BuildRequires:  cargo
BuildRequires:  rust
# The Windows plugin host, openxlr-winhost.exe, is built with mingw and
# linked statically, so its C++ runtime and threads library are inside.
# Wine runs it and is not needed to build it.
BuildRequires:  mingw64-gcc
BuildRequires:  mingw64-gcc-c++
BuildRequires:  mingw64-winpthreads-static
# The helper's Windows backend asks RTKit for a real-time thread over D-Bus.
BuildRequires:  dbus-devel

# Prebuilt .NET assemblies; dependencies are declared by hand, matching
# the Debian and Arch packages.
AutoReqProv:    no
Requires:       aspnetcore-runtime-10.0
Requires:       pipewire
# pw-dump, pw-link, pw-cli and pw-loopback build the submix graph; minimal
# and cloud installs leave this package out.
Requires:       pipewire-utils
Requires:       pipewire-pulseaudio
Requires:       wireplumber
Requires:       pulseaudio-libs
Requires:       libusb1
Requires:       lilv-libs
Requires:       libsndfile
Requires:       fontconfig
Requires:       libX11
Requires:       libICE
Requires:       libSM
Requires:       glib2
Requires:       dbus-libs
Recommends:     alsa-utils
Recommends:     pulseaudio-utils
Recommends:     xdg-utils
Recommends:     /usr/bin/xprop
# SVG application icons in the window are drawn through GdkPixbuf and its
# librsvg loader; without them the window falls back to PNG icons.
Recommends:     gdk-pixbuf2
Recommends:     librsvg2
Suggests:       ladspa-swh-plugins
Suggests:       lsp-plugins-lv2
Suggests:       openxlr-yabridge
# Runs Windows plugins on the Windows plugin host above.
Suggests:       wine

# Keep the platform's final processing, then hash the finished payload.
%global __os_install_post %{__os_install_post}\
python3 packaging/install_receipt.py --root %{buildroot} --prefix %{_prefix} --manager rpm --version %{version}-%{release}\
%{nil}

%description
A Wave Link replacement for Linux. It controls Elgato XLR interfaces
and the Wave microphones over reverse-engineered USB protocols: gain, DSP,
phantom power, output routing and the hardware mixer. It includes a
PipeWire submixer with per-application channels, virtual microphones,
multi-output monitoring and a dedicated mix for a second computer on
the USB Aux port, plus an OpenDeck plugin for Stream Deck control.

Supported devices: Wave XLR Pro, XLR Dock and XLR Dock MK.2
(Stream Deck+ modules), Wave XLR, Wave XLR MK.2, Wave:3, Wave:3 MK.2,
Wave:1 and Wave Neo.

After installing, enable the per-user daemon with
"systemctl --user enable --now openxlr-daemon" and replug the
interface once so the udev rule applies.

%prep
%autosetup
install -Dm644 %{SOURCE1} native/deepfilter/model/DeepFilterNet3_onnx.tar.gz

%build
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 \
       DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
# The native build fails rather than leave DeepFilterNet or the Windows
# plugin host out.
export DEEPFILTER=1
export WINHOST=1
dotnet publish src/OpenXLR.Daemon -c Release -r linux-x64 \
    --self-contained false -p:RestoreLockedMode=true \
    -p:EnableNativeLv2Host=true -o out/daemon
dotnet publish src/OpenXLR.UI -c Release -r linux-x64 \
    --self-contained false -p:RestoreLockedMode=true -o out/ui
dotnet publish src/OpenXLR.Tui -c Release -r linux-x64 \
    --self-contained false -p:RestoreLockedMode=true -o out/tui

%install
install -dm755 %{buildroot}%{_prefix}/lib/openxlr
cp -r out/daemon %{buildroot}%{_prefix}/lib/openxlr/daemon
cp -r out/ui %{buildroot}%{_prefix}/lib/openxlr/ui
cp -r out/tui %{buildroot}%{_prefix}/lib/openxlr/tui
# Assemblies are data; apphosts and the control launcher are executable.
find %{buildroot}%{_prefix}/lib/openxlr -type f -exec chmod 644 {} +
chmod 755 %{buildroot}%{_prefix}/lib/openxlr/daemon/OpenXLR.Daemon \
    %{buildroot}%{_prefix}/lib/openxlr/daemon/openxlr-control \
    %{buildroot}%{_prefix}/lib/openxlr/daemon/openxlr-lv2-host \
    %{buildroot}%{_prefix}/lib/openxlr/ui/OpenXLR.UI \
    %{buildroot}%{_prefix}/lib/openxlr/tui/openxlr-tui

install -dm755 %{buildroot}%{_bindir}
ln -s ../lib/openxlr/daemon/openxlr-control %{buildroot}%{_bindir}/openxlr-control
printf '#!/bin/sh\nexec %{_prefix}/lib/openxlr/daemon/OpenXLR.Daemon "$@"\n' \
    > %{buildroot}%{_bindir}/openxlr-daemon
printf '#!/bin/sh\nexec %{_prefix}/lib/openxlr/ui/OpenXLR.UI "$@"\n' \
    > %{buildroot}%{_bindir}/openxlr
printf '#!/bin/sh\nexec %{_prefix}/lib/openxlr/tui/openxlr-tui "$@"\n' \
    > %{buildroot}%{_bindir}/openxlr-tui
chmod 755 %{buildroot}%{_bindir}/openxlr-daemon %{buildroot}%{_bindir}/openxlr \
    %{buildroot}%{_bindir}/openxlr-tui

# Native messaging for the separately installed browser companion.
sed 's|/usr/bin/openxlr|%{_bindir}/openxlr|' browser/native-host.json > browser-host.json
install -Dm644 browser-host.json \
    %{buildroot}%{_sysconfdir}/chromium/native-messaging-hosts/com.emaspa.openxlr.browser.json
install -Dm644 browser-host.json \
    %{buildroot}%{_sysconfdir}/opt/chrome/native-messaging-hosts/com.emaspa.openxlr.browser.json

install -Dm644 packaging/70-openxlr.rules \
    %{buildroot}%{_udevrulesdir}/70-openxlr.rules
install -Dm644 packaging/50-xlr-dock-capture-hold.conf \
    %{buildroot}%{_datadir}/wireplumber/wireplumber.conf.d/50-xlr-dock-capture-hold.conf
install -Dm644 packaging/51-openxlr-pro-raw-names.conf \
    %{buildroot}%{_datadir}/wireplumber/wireplumber.conf.d/51-openxlr-pro-raw-names.conf
install -Dm644 packaging/52-openxlr-mk1-capture-hold.conf \
    %{buildroot}%{_datadir}/wireplumber/wireplumber.conf.d/52-openxlr-mk1-capture-hold.conf
install -Dm644 packaging/53-openxlr-wave3-capture-hold.conf \
    %{buildroot}%{_datadir}/wireplumber/wireplumber.conf.d/53-openxlr-wave3-capture-hold.conf
install -Dm644 packaging/55-openxlr-wave3-mk2-playback.conf \
    %{buildroot}%{_datadir}/wireplumber/wireplumber.conf.d/55-openxlr-wave3-mk2-playback.conf

# The reference unit points into a source checkout; the package runs
# the wrapper.
sed 's|^ExecStart=.*|ExecStart=%{_bindir}/openxlr-daemon|' \
    packaging/openxlr-daemon.service > openxlr-daemon.service
install -Dm644 openxlr-daemon.service \
    %{buildroot}%{_userunitdir}/openxlr-daemon.service
install -Dm644 packaging/pipewire-pulse-openxlr.conf \
    %{buildroot}%{_userunitdir}/pipewire-pulse.service.d/openxlr.conf
install -Dm644 packaging/pipewire-openxlr.conf \
    %{buildroot}%{_userunitdir}/pipewire.service.d/openxlr.conf

install -Dm644 packaging/openxlr.desktop \
    %{buildroot}%{_datadir}/applications/openxlr.desktop
for size in 16 32 48 64 128 256; do
    install -Dm644 src/OpenXLR.UI/Assets/icon-$size.png \
        %{buildroot}%{_datadir}/icons/hicolor/${size}x${size}/apps/openxlr.png
done
install -Dm644 src/OpenXLR.UI/Assets/icon.svg \
    %{buildroot}%{_datadir}/icons/hicolor/scalable/apps/openxlr.svg

# OpenDeck loads plugins from the user's config dir; ship it for copying.
install -dm755 %{buildroot}%{_datadir}/openxlr
cp -r plugin/com.emaspa.openxlr.sdPlugin %{buildroot}%{_datadir}/openxlr/
install -dm755 %{buildroot}%{_datadir}/gnome-shell/extensions/openxlr-focus@emaspa.github.com
install -m644 packaging/gnome/openxlr-focus@emaspa.github.com/* \
    %{buildroot}%{_datadir}/gnome-shell/extensions/openxlr-focus@emaspa.github.com/
find %{buildroot}%{_datadir}/openxlr -type f -exec chmod 644 {} +
find %{buildroot}%{_datadir}/openxlr -type d -exec chmod 755 {} +

install -Dm644 LICENSE %{buildroot}%{_licensedir}/openxlr/LICENSE
# The notices of the code the native helper carries.
install -Dm644 native/rnnoise/COPYING %{buildroot}%{_licensedir}/openxlr/rnnoise/COPYING
install -Dm644 native/deepfilter/libdf/LICENSE-MIT \
    %{buildroot}%{_licensedir}/openxlr/deepfilter/LICENSE-MIT
install -Dm644 native/deepfilter/libdf/LICENSE-APACHE \
    %{buildroot}%{_licensedir}/openxlr/deepfilter/LICENSE-APACHE
install -Dm644 native/signalsmith/LICENSE.txt \
    %{buildroot}%{_licensedir}/openxlr/signalsmith/stretch/LICENSE.txt
install -Dm644 native/signalsmith/signalsmith-linear/LICENSE.txt \
    %{buildroot}%{_licensedir}/openxlr/signalsmith/linear/LICENSE.txt
install -Dm644 native/clap/LICENSE %{buildroot}%{_licensedir}/openxlr/clap/LICENSE
install -Dm644 native/vst3/LICENSE %{buildroot}%{_licensedir}/openxlr/vst3/LICENSE
# The MinGW-w64 runtime and winpthreads, linked statically into the Windows plugin host.
install -Dm644 native/winhost/NOTICE %{buildroot}%{_licensedir}/openxlr/winhost/NOTICE
# The starter sounds' sources and authors; the clips are installed beside the daemon.
install -Dm644 packaging/starter-sounds/CREDITS \
    %{buildroot}%{_licensedir}/openxlr/starter-sounds/CREDITS
# Fira Sans Condensed, compiled into the UI for the Hi-Fi skins.
install -Dm644 src/OpenXLR.UI/Assets/Fonts/OFL.txt \
    %{buildroot}%{_licensedir}/openxlr/fira-sans/OFL.txt
# OpenXLR Segment 7 and 14, from DSEG, compiled into the UI for the VFD skins.
install -Dm644 src/OpenXLR.UI/Assets/Fonts/DSEG-OFL.txt \
    %{buildroot}%{_licensedir}/openxlr/dseg/OFL.txt
install -Dm644 README.md %{buildroot}%{_docdir}/openxlr/README.md

%post
/usr/bin/udevadm control --reload 2>/dev/null || :
# The rule only concerns Elgato's vendor id; replay events for those devices alone.
/usr/bin/udevadm trigger --subsystem-match=usb --attr-match=idVendor=0fd9 2>/dev/null || :
cat <<'MSG'
OpenXLR: replug your interface once so the udev rule applies.
Start the daemon:  systemctl --user enable --now openxlr-daemon
Start the mixer:   openxlr   (or from your application menu)
In a terminal:     openxlr-tui
Stream Deck via OpenDeck:
  cp -r /usr/share/openxlr/com.emaspa.openxlr.sdPlugin ~/.config/opendeck/plugins/
MSG

%files
%license %{_licensedir}/openxlr/LICENSE
%license %{_licensedir}/openxlr/rnnoise/
%license %{_licensedir}/openxlr/deepfilter/
%license %{_licensedir}/openxlr/signalsmith/
%license %{_licensedir}/openxlr/clap/
%license %{_licensedir}/openxlr/vst3/
%license %{_licensedir}/openxlr/winhost/
%license %{_licensedir}/openxlr/starter-sounds/
%license %{_licensedir}/openxlr/fira-sans/
%license %{_licensedir}/openxlr/dseg/
%doc %{_docdir}/openxlr/README.md
%{_prefix}/lib/openxlr/
%{_bindir}/openxlr
%{_bindir}/openxlr-daemon
%{_bindir}/openxlr-control
%{_bindir}/openxlr-tui
%config(noreplace) %{_sysconfdir}/chromium/native-messaging-hosts/com.emaspa.openxlr.browser.json
%config(noreplace) %{_sysconfdir}/opt/chrome/native-messaging-hosts/com.emaspa.openxlr.browser.json
%{_udevrulesdir}/70-openxlr.rules
%{_datadir}/wireplumber/wireplumber.conf.d/50-xlr-dock-capture-hold.conf
%{_datadir}/wireplumber/wireplumber.conf.d/51-openxlr-pro-raw-names.conf
%{_datadir}/wireplumber/wireplumber.conf.d/52-openxlr-mk1-capture-hold.conf
%{_datadir}/wireplumber/wireplumber.conf.d/53-openxlr-wave3-capture-hold.conf
%{_datadir}/wireplumber/wireplumber.conf.d/55-openxlr-wave3-mk2-playback.conf
%{_userunitdir}/openxlr-daemon.service
%{_userunitdir}/pipewire-pulse.service.d/openxlr.conf
%{_userunitdir}/pipewire.service.d/openxlr.conf
%{_datadir}/applications/openxlr.desktop
%{_datadir}/icons/hicolor/*/apps/openxlr.*
%{_datadir}/openxlr/
%{_datadir}/gnome-shell/extensions/openxlr-focus@emaspa.github.com/

%changelog
* Thu Dec 31 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.9.12-1
- Every application channel takes a chain of stereo plugins of its own, before its volume and its sends, so a compressor on one application or on the soundboard leaves the microphone alone (#988).

* Tue Dec 29 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.9.11-1
- A unit without the Wave XLR Pro's extra inputs no longer gets PipeWire devices for XLR 2, Aux In, Line In and the Aux mix, so Windows games under Proton open faster; the devices come with a unit that has the hardware, with the levels and mutes the layout kept (#985).

* Sun Dec 13 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.9.10-1
- On the original Wave XLR the mute pad no longer silences the headphones: the mute stays on the interface instead of the card's shared mute switch, and a switch an earlier release left off is turned back on at connect (#975).

* Mon Dec 07 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.9.9-1
- Per-app routing keeps working when pw-dump is older than the PipeWire server and writes params without a key, as the Flatpak's tools did on a PipeWire 1.6 host while a screencast ran (#969).
- The Flatpak builds PipeWire 1.6.12 and WirePlumber 0.5.19.

* Tue Dec 01 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.9.8-1
- The OpenDeck Toggle key has an off and an on state that follow OpenXLR, and each state can show an image of the user's own from OpenDeck's icon editor.

* Tue Dec 01 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.9.7-1
- Wave Neo support: gain, mute, the touch mute, headphone volume and the brightness of the light behind the touch mute, without detaching the kernel's audio driver.
- The Neo's light brightness is kept and written back every time the microphone connects.

* Sun Nov 29 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.9.6-1
- Every EQ has an overall gain from -20 to +20 dB, saved with each EQ profile; a Wave FX unit's EQ runs in software while it is not 0 dB.
- Avalonia 12.2.

* Sat Nov 28 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.9.5-1
- Windows VST3 and CLAP plugins run on a Windows plugin host built into the package, editors included, with Wine as the only addition.
- Inserts and plugin folders move from yabridge on update, with a host choice per plugin and for all of them; the companion is frozen.
- French joins the languages, applications play up to 150% and routed browser tabs up to 125%.
- Fixes in the plugin host, the daemon, the devices, the Deck plugin and the Omarchy bar plugin.

* Tue Nov 24 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.9.4-1
- An application's playback volume counts a separate gain PipeWire holds on its stream, and a change of the volume sets that gain back to unity.

* Fri Nov 20 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.9.3-1
- The UI and the terminal mixer read the chosen skin again when its files change, so a skin written by a theme tool follows the desktop.
- Reload brings back a chosen skin whose folder was missing once the folder returns.
- The Windows bridge companion's Debian recipe builds in Launchpad's tree.

* Wed Nov 18 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.9.2-1
- Windows plugin editors take clicks again on KWin 6.8.3: the plugin host shows the hidden Wine window again.
- The LV2 catalogue is read by the plugin host in a scan of its own, and a bundle that crashes or stalls it is skipped.
- Plugin host fixes for LV2 port kinds, CLAP port counts, CLAP editor requests and X errors on plugin threads.
- Plugin and helper search paths keep only absolute entries.
- The plugin host is built with hardening flags, and openxlr-yabridge revision 4 hardens the companion's plugin libraries.
- The control socket directory and its parent are checked before use.
- Skins cannot read outside their folder or stall the UI with a device or pipe.
- The browser companion captures only tabs activated in its popup.
- The Deck plugin drops a message it cannot use instead of exiting.
- Release assets are built and attested from the tag before the release is published.

* Wed Nov 18 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.9.1-1
- Pro: Line Out's level is a control, set in the HEADPHONES card under Phones 2, and kept by hardware mixing
- Mixer: the phantom power lamp on a matrix row's Mic button shows only while phantom power is on

* Mon Nov 16 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.9.0-1
- Mixer: linked sends, one fader for a channel in every mix, with a Deck key
- Daemon: the mixer is rebuilt in place after a pipewire-pulse restart instead of the daemon restarting
- Daemon: a restore that fails partway is retried, and mixer.json keeps a backup and a version
- Daemon: mixer commands wait for the build, and errors are answered instead of closing the connection
- UI: greyed sections and a notice when the daemon is down or refuses a change
- Packaging: raise PipeWire's own open-file limit, so a WirePlumber restart no longer leaves streams unlinked

* Sun Nov 15 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.8.1-1
- Deck: OpenDeck's icon editor no longer flickers or drops typing on OpenXLR dials and keys
- UI: Avalonia 12.1.6

* Sat Nov 14 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.8.0-1
- Mixer: undo and redo for levels, mutes, processing, insert chains and the unit's controls, shared by every client
- UI, Deck and terminal mixer: undo and redo buttons, keys and shortcuts
- Diagnostics: mark a glitch against a daemon event timeline, from the UI or a desktop key
- Desktop keys: microphone mute and push to talk
- Mic setup: measure the room for the expander's threshold
- Devices: ClipGuard and the mic/PC crossfade on the original Wave XLR
- Mixer: Stream, Chat and Aux carry their master and mute on the mix sink, one write per move
- Mixer: an option lets a Bluetooth output switch to another device while its feed is silent
- UI: faders send one value at a time; no older daemon warning during a restart

* Fri Nov 13 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.7.1-1
- Skins: Broadcast Amber and Broadcast Blue
- Skins: VFD Amber, VFD Blue and VFD Classic, with the OpenXLR Segment fonts
- Deck: keys and dial strips drawn as a display on the VFD skins
- Docs: README, roadmap, features and manual brought to 0.7.0

* Thu Nov 12 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.7.0-1
- Mixer: playback volume for each application, remembered per program
- Browser: playback volume for routed tabs, per tab or per website
- Ducking: one to eight keys, and the Wave XLR Pro's own inputs as targets
- Mixer: a maximizer per mix and section levels on the Wave XLR Pro in hardware mixing
- Devices: raw capture before the unit's processing on the Wave XLR Pro and the Wave XLR MK.2
- Devices: Wave XLR MK.2 LED ring, meters and status, ClipGuard and gain lock on firmware 1.0.15
- Mixer: EQ band gains from -20 to +20 dB
- Mixer: return pairs stay with their inputs in hardware mixing
- Mixer: lock the active PipeWire output volume
- UI: Higher voice EQ preset, Mic setup gain lock, green lock keys

* Mon Nov 09 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.6.5-1
- UI: Hi-Fi Classic, Hi-Fi with a green display whose meters turn yellow and then red
- UI: the Profiles button names the active profile
- Build: the native helper builds in parallel and rebuilds only what a change touches
- Docs: keeping your settings on a new installation

* Mon Nov 09 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.6.4-1
- Mixer: a Windows game under Wine or Proton with no desktop entry shows the icon inside its executable
- UI: Avalonia 12.1.5

* Sat Nov 07 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.6.3-1
- Skins: Hi-Fi and Hi-Fi Amber, a 1980s separates stack drawn with images, with Fira Sans Condensed carried in the UI
- Skins: built-in skins can carry images, a skin can round the UI's corners and name the size the UI opens at
- Skins: mix bank pickers as keys, backlit names, red icons on muted channels, lens lamps and the version beside the title
- UI: wide windows widen the matrix and application tiles in Broadcast, Wave and Compact Desk
- Mic setup: the Level step edits the input gain, with a field for an exact value
- Daemon: a USB microphone capture whose hardware position stops is reopened

* Fri Nov 06 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.6.2-1
- Mixer: a capture input can run its device on its own clock, bridged into the mixer, for capture cards that garble or drop off USB while they follow another clock
- Profiles: each capture input's own clock
- UI: the Own clock switch in INPUTS, the mix matrix and the terminal mixer, with the bridge's delay and dropouts
- Diagnostics: the USB controllers and their chips

* Fri Nov 06 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.6.1-1
- Mixer: an editable EQ on every output mix, with four listening curves, running ahead of the mix's plugins
- Mixer: an EQ on stereo capture inputs, and a mute on a capture input's source beside its gain
- Mixer: hear the microphones dry on chosen monitor mixes
- Mixer: the audio clock in the state, Signal flow and Options, with a picker and the driven unit's input as the default clock
- Mixer: WebKitGTK applications are told apart by name
- Pro: hardware mixing keeps the Pro's sink with a Wave XLR MK.2 attached, and keeps a saved jack level above 0 dB
- Daemon: settings saves are no longer held back while the Pro mixes
- Profiles: each capture input's gain and source mute
- UI: Options in five tabs, a first-launch guide, three microphone EQ presets, the EQ editor says when this computer runs the EQ
- Browser and Deck: tab route controls in the popup, popup activation and clip key fixes

* Wed Nov 04 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.6.0-1
- Pro: hardware mixing (experimental) builds each jack's feed and the Aux mix in the unit, with per-channel ducking, processed microphones on return pairs and a cue pair for auditions
- Pro: ducking on the unit reaches the USB Aux port
- Pro: a profile recalled in hardware mixing keeps its headphone levels
- Wave:3: the mute and headphone level the desktop restores after a replug are written back
- Daemon: idle work cut (registry reads, ALSA control events, no repeated state broadcasts, cheaper USB scan, pw-link asked once per port change)
- Mixer: ALSA clients are named after their program, and kded5 and kded6 read KDE
- UI: five text sizes, Compact Desk fills wide layouts, volume chips on matrix rows and mix columns, application icons in the Manage window
- Deck: the monitor output keys refill once the outputs arrive

* Mon Nov 02 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.5.1-1
- Daemon: a microphone card on a profile without capture is switched to one with capture, or the problem is reported
- UI: each profile row saves over that profile, and deleting a profile asks first
- Deck: a dial's step per tick is chosen in its settings
- Deck: dial turns pending when the daemon disconnects are discarded
- Packaging: the companion README explains the 5.1.1.54 label

* Sun Nov 01 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.5.0-1
- Mixer: a compressor and an expander per microphone, each with its own window
- Devices: the compressor and expander run on the unit's own processor on the MK.2 units and the Pro
- Mixer: custom ducking sensitivity, amount and speed, set with sliders that mark the presets
- UI: EQ profiles in the EQ editor, kept by the daemon, with three built-in profiles
- Deck: a key per EQ profile loads it on a microphone
- Plugins: run a plugin on its own block of 1024 samples, which adds a fixed delay
- Plugins: the controls window shows the measured plugin delay beside the reported one
- Daemon: diagnostics hold the whole boot's journals, a kernel log and the ALSA device status
- Packaging: openxlr-yabridge revision 3 gives Windows plugins the system disk's identity

* Sat Oct 31 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.3.6-1
- Wave XLR Pro: the zero-latency path turns off while XLR 1 has software processing, so the jacks play the processed voice
- Wave XLR Pro: XLR 2 gets its own zero-latency path at its Monitor send's level
- Wave XLR Pro: only the Monitor mix plays on the headphone jacks, other USB playback pairs are taken out of the jacks' mix
- Mixer: noise removal reports its own delay, the voice changer reports its delay apart
- Plugins: yabridge wrappers whose Windows source is missing are refused before they load

* Fri Oct 30 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.3.5-1
- Voice changer on every microphone with eleven voices, in its own window, the terminal mixer, Deck keys and the API
- Wave XLR Pro: the microphone reaches the headphone jacks again through the real zero-latency path, at the Monitor send's level
- Wave XLR Pro: the Mic/PC crossfade is removed, its byte is the microphone's level in the jacks' mix
- Daemon: the Pro's output selector sync is serialised, so a sweep cannot undo a command

* Fri Oct 30 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.3.4-1
- Soundboard window opens on its own: it stays open when the UI is minimized and pressing a pad no longer brings the UI forward
- About lists every supported device, and two hints say the UI instead of the window
- Deck Toggle inspector names every feed it cycles
- PPA source vendors every listed .NET runtime pack version
- Documentation brought up to date with 0.3.3

* Fri Oct 30 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.3.3-1
- Soundboard: clips played into SFX, with pages, pad colours, audition in the monitor mixes, deck keys, desktop keys, a terminal tab and CC0 starter sounds
- Wave:3 MK.2 support: gain, mute, headphones, crossfade, hardware EQ, low cut, expander, voice tune, compressor and ClipGuard
- Wave:3 MK.2 headphones open as float, so the microphone keeps running while they play
- Recover microphone in Options for a Wave:3 MK.2 whose capture stalls
- The interface picked last is driven again after a restart
- Focused application on Niri, X11 and for Flatpak apps, and an optional GNOME focus extension
- Smaller noise removal blocks settle after two seconds

* Wed Oct 28 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.3.1-1
- Block size option in Options sets PipeWire's block for OpenXLR's graph
- Level meters ask for PipeWire's default block instead of 50 ms
- DeepFilterNet's delay follows the audio block
- A plugin putting out NaN on pure silence keeps running
- Capture gain range lookups retry after a failure
- Mic setup keeps the microphone on the channel while it starts and stops
- Fixes for the hardware EQ after long uptimes and for DeepFilterNet workers
- Fixes for noise controls, update notices, preset export and Deck dials
- Terminal mixer and browser companion fixes

* Tue Oct 27 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.3.0-1
- Mixer: noise removal per microphone with RNNoise or DeepFilterNet 3, built into every package.
- Mic setup: a guided window for position, level, listening and shape, replacing Sound Check, with a gain suggestion.
- Mixer: the microphone EQ takes one to sixteen bands; the terminal mixer and the Deck edit its bands.
- Window: the separate mixer window scales to 125 to 300 percent, to fit the window or a custom size.
- Mixer: automatic routing of new applications can be turned off.
- Daemon: the control API moves to a Unix socket with peer credentials; no token or TCP port.

* Mon Oct 26 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.2.6-1
- Devices: the Wave XLR Pro no longer plays Line In straight to the headphone jacks beside its channel.
- Devices: a Level Lock for the Wave XLR Pro's Line In, in the UI, the Deck and the terminal mixer.
- Devices: the Wave XLR Pro's Line In gain is capped at 40 dB.
- UI: a selected output that is unplugged keeps its name instead of its device id.

* Sun Oct 25 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.2.5-1
- Mixer: Line In on the Wave XLR Pro is its own channel with the jack's hardware gain, separate from Aux In.
- Mixer: capture inputs on sources OpenXLR does not drive have a gain control, the device's own gain when it has one.
- UI: the Aux In, Line In and capture input readouts show the gain and switch to the volume while the fader moves.
- UI: the Compact Desk skin, Options beside the mixer, output rows sized for one headphone jack, and the Italian review.
- Deck: focused application routing on Sway and Hyprland.
- Plugins: a CLAP or VST3 plugin that keeps failing to process audio is restarted instead of leaving its chain silent.

* Sun Oct 25 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.2.4-1
- Mixer: internal effect stages are no longer offered as microphones or outputs, and the sweep holds them at full volume.
- Devices: the Wave XLR Pro's headphone jacks play the Monitor mix at 0 dB even when Wave Link left that level lower on the unit.
- Plugins: a native plugin host that sees NaN or infinite samples silences the block and is restarted under the chain's restart limit.
- Sound Check: a session the plugin host ends says the host's last message, in the UI and in the daemon log.
- Diagnostics: the archive records the UI's and the daemon's full build versions, with the source commit when the build has one.

* Sat Oct 24 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.2.3-1
- Devices: the Wave XLR keeps its ALSA mute and headphone controls in step with the unit, and its capture volume at the unit's gain, as the Wave:3 does; a missing amixer no longer stops polling.
- UI: Restart daemon recovers a service stopped by systemd's start limit, and the software mixer switch restarts in the background.
- Plugins: VST3 editors and timers are torn down without a use-after-free; a failed host keeps its last nonblank error line.
- Diagnostics: the export adds audio journals, pw-top, client lists and a merged graph dump; copies are bounded and special files refused.
- Browser: a failed output lookup stops only the tabs it affects, and a damaged saved output choice is reset.
- Flatpak: SteamOS and Bazzite, a user service for audio in Game Mode, and the restartDaemon command.

* Fri Oct 23 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.2.2-1
- Ducking: the Wave XLR Pro now ducks the headphone jacks and Line Out on its own processor when the setup fits, keyed by XLR 1; the daemon writes both bits of a ducked pair's field, which the unit needs.
- UI: a mix matrix row shows the input's gain under its Mic button, and the volume while the volume fader moves.
- Docs: the Pro's five mix sections mapped in the protocol notes; a shorter readme with limitations and plans; the Wave:3 and Wave:1 out of beta; the EQ on the unit verified on the Pro and the MK.2 family; no Flathub release.
- Tools: the Pro probe can commit and write a whole block.

* Fri Oct 23 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.2.1-1
- Browser: Chromium tabs routed to separate OpenXLR channels through an optional browser companion, with a Browser tabs window, website defaults and Activate from the UI; the packages install its native messaging host.
- Monitor: an output can hear several mixes, every monitor mix can be renamed, reordered or deleted, and monitor mutes reach the physical outputs.
- Mixer: an option pauses microphone sends with monitoring; hardware outputs are named without their ALSA profile; pending settings survive unchanged renames.
- UI: Italian, Tagalog, Bisaya and Serbian translations; a quieter Broadcast and Wave matrix; Ko-fi in About.
- Fixes: CLAP plugins that unregister host sources while closing no longer crash the host; diagnostics keep pw-dump.json valid; desktop keys survive a refused portal app ID.

* Wed Oct 21 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.2.0-1
- EQ: a four-band microphone EQ on XLR 1, XLR 2 and mono capture inputs, in software or on the Wave XLR Pro and MK.2 units, with an editor and a switch for where it runs.
- Ducking: a key microphone lowers chosen channels in chosen mixes while it is loud, in software on every device, set up in the Ducking window, the terminal mixer and a Stream Deck key.
- Capture inputs: any capture source as a full microphone strip with its own plugin chain, Sound Check, EQ, the controls of the Elgato unit it belongs to, and a source changed in place.
- Mixer: a volume for every channel, hidden channels and mixes, monitor pause from desktop mute keys, and a steadier graph.
- UI: Broadcast is the default skin for installs that never chose one; Wave and Nyan Pink skins; application icons and columns.
- Devices: the Wave:3 capture is held open by a WirePlumber rule; a Pro direct mic path left on by another program is switched off.
- Daemon: bounded shutdown, startup graph retry, device state from the last good read, a user service that starts where capabilities cannot be dropped.

* Sun Oct 18 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.70-1
- UI: skins can rearrange the UI: a layout tree of stacks, grids and docks places the header and the five sections, with templates for an input rack, mix banks, a mix matrix, an output toolbar and an application list, and Arrange mode moves sections within what the skin allows.
- UI: Broadcast, a new skin shipped with the application, draws the submixer as a mix matrix, a row per channel and a column per mix, and is the complete example of a layout skin; a copy to start from is in docs/examples/skins.
- UI: channels, mixes and the headphone outputs take an icon from a built-in set of twenty-two vector icons, with a default by kind, a picker when a channel or mix is created and in Appearance; a skin may add icons of its own.
- UI: the button that opens a plugin chain is green while a plugin in it is processing and red when the chain's plugins are all bypassed or failed.
- Plugin: Stream Deck keys draw a channel's or mix's icon from the same set in its colour.
- Devices: the Wave:1's gain, mute and headphone writes are verified on hardware from an owner's archive; a gain write the Wave:3 firmware drops is no longer reported as taken.
- Devices: the Wave:3's microphone to computer mix ran the other way from the crossfade and is mirrored.
- API: appearance.icon takes a name, none or a legacy glyph; the state carries appearance.defaultIcon and mixer.outputAppearance; createChannel and createMix take an optional icon; setLayoutAppearance takes output.

* Sun Oct 18 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.61-1
- UI: Spanish translation, chosen as Español in Options; a saved regional tag such as es-MX shows as its language in the picker.
- UI: in a narrow UI the MONITOR device picker sits above the volume row, long output names shorten with an ellipsis and the full name shows on hover.
- UI: the German startup repair hint is complete.
- Mixer: a monitor output selection changed while the hardware stream restarts is kept, and a restart that finishes after teardown no longer reconnects outputs.
- Devices: the Wave:1 moves to beta after an owner's diagnostics showed detection, the config block, the firmware line and the desktop volume mirror working; the setters await that owner's second run.
- Devices: saved hardware snapshots must be regular JSON files of at most 64 KiB; an unreadable one is logged on restore and reported by Reset.
- Daemon: a daemon.json with duplicate keys is reported as unreadable and never written over.
- Plugins: CLAP read-only parameters are queried on the main thread with the status tick, as CLAP requires, instead of from the audio callback.

* Sat Oct 17 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.60-1
- Devices: the Wave:1 (0fd9:006e) is recognized and driven with the Wave:3's controls, from the Wave:3's backend under its own id; coded only, never run on a Wave:1, and owners are asked for diagnostics. The udev rule gains the id.
- UI: the submixer can pop out into its own resizable window for a second display and return to the main UI; plugin windows opened from it close with it, and deleted channels, mixes and inserts discard their pending changes.
- UI: faders move in one-point steps with the arrow keys and ten-point page steps; Shift before dragging gives fine control; device faders step in their displayed units.
- UI: INPUT CHANNELS and OUTPUT MIXES headings in the submixer, in English and German.
- UI: a second launch during startup shows the first instance's window once ready instead of being lost.
- UI: diagnostics mask quoted, escaped and long credential values in scan logs, and omit a log when masking times out.
- Daemon: profile files are limited to 8 MiB and recall markers to 1 KiB, special files are refused before reading, an invalid recall name is rejected, and a deletion keeps the active profile when its marker cannot be read.
- Docs: a capture guide for the unmapped hardware effects.

* Fri Oct 16 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.51-1
- Window: German translation of the UI. Deutsch is listed in Options and chosen for German desktop locales; numbers and the values sent to the daemon are unchanged.
- Installation: the deb, RPM, AUR and Nix packages carry a receipt of their files. openxlr doctor checks an installation against it, says whether the running daemon is the installed build, keeps past inventories for leftover checks and names the repair command for each finding.
- Window: startup files written by any earlier version are adopted on upgrade, so Options can turn startup off and repair a stale unit; openxlr installation repair-startup and remove-startup do the same from a terminal.
- Mixer: the internal filter nodes are hidden and exempt from WirePlumber's saved state; a saved mute restored onto an XLR Dock's microphone filter had silenced the channel.
- Packaging: the yabridge companion builds carry a receipt, and the package-free /usr/local install adopts installs made before receipts.

* Sun Oct 11 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.50-1
- Window: Arrange moved into the header between Profiles and Flow; Reset sections shows under the header while arranging.
- Window: Desktop keys moved from the header into a DESKTOP card in Options, which opens the same dialog.
- Window: Avalonia 12.1.4.

* Fri Oct 09 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.49-1
- Devices: the Wave:3 (0fd9:0070) is supported in beta. One user's quick test on their own unit found the microphone and saw gain, mute, headphone volume and the monitor balance answer; ClipGuard and the monitor balance direction are unchecked.
- Devices: the Wave:3's mute and headphone level are kept in step with the desktop's sound settings in both directions, and its gain is passed to them; Options shows its firmware version. Neither has run on a Wave:3 yet.
- Window, terminal mixer and OpenDeck plugin: gain controls stop at the connected device's highest gain, 80 dB on the Wave XLR Pro and the MK.2 family, 75 dB on the Wave XLR and the first XLR Dock, 40 dB on the Wave:3, published as capabilities.gainMaxDb.

* Thu Oct 08 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.48-1
- Devices: more than one Wave interface at a time. Every unit is listed by its USB instance, and up to four units beside the primary can be driven as additional interfaces from Options, each with its own controls and remembered settings and a capture channel from its source. Run with a Wave XLR Pro and an XLR Dock.
- Mixer: monitor mixes you add without a virtual microphone, exclusive channel groups, an icon, a colour and a hidden flag for every channel and mix, drag handles to arrange sections and tiles, and compact and mini views of the submixer.
- Plugins: Sound Check loops a recorded sample of XLR 1 or XLR 2 through its live effects; effect chains can be copied, compared A/B and saved as presets; plugin search folders and a rescan from one window; optional latency compensation across mixes; an LV2 insert the filter chain refuses runs in the native host, with its editor.
- Window: system, light and dark appearance for Material, Touch sizing for the mixer controls, the 150% buttons follow Plasma's Raise maximum volume, the mixer cards follow the window width, every window string comes from one English catalogue, and unknown keys in ui.json are kept.
- Daemon: the state, channels, mixes, inserts, plugins and diagnostics are readable over the HTTP API; switching the active device releases the old one and saves its settings; routes left incomplete are repaired; slow clients stay in step after state changes.
- OpenDeck plugin: monitor mixes and exclusive groups from the keys, dial titles separate from key titles, rapid output key presses kept in order, and the Deck follows the window's palette.
- Terminal mixer: follows Material's appearance mode and keeps starting when the saved appearance or a skin is unreadable.
- Project: CI and CodeQL run on every pushed branch; the Omarchy QML check passes with Qt 6.12.

* Fri Oct 02 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.47-1
- Plugin inserts: a VST3 plugin that reports a latency change after it starts now runs. The host took the report as a request for a fresh process, so a plugin that sizes its lookahead on activation, as many denoisers and FFT plugins do, was restarted three times and then switched off. Reported and diagnosed by @onlykshitij (#205).
- Plugin inserts: a plugin host that stops after it has started says why. Its last message is written to the daemon's log each time the chain stops and is shown on the insert after the "kept failing" reason. With OPENXLR_HOST_TRACE set on the service, the host's trace lines reach the log, up to 64 for each host process.
- Window: slider edits that are still queued are sent before a profile is saved or recalled.
- Mixer: a send's pending volume and mute writes are kept when a failed settings save restores a deleted layout cell, so a write PipeWire refused for a moment still reaches it.
- Project: Avalonia moves to 12.1.3.

* Mon Sep 21 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.46-1
- Devices: the XLR Dock MK.2 works on both of the revisions in the field. They answer their settings on different USB addresses, and the daemon now works out which one a dock uses every time it connects. A dock that failed every settings read with a pipe error, and so never connected, works on this release.
- Devices: a backend for the Wave:3, coded from public protocol research. Gain, mute, ClipGuard, headphone volume and the direct monitor balance are mapped, and the low cut stays the submixer's. Nobody on the project owns a Wave:3, so no control has been run on the hardware; docs/hardware-support.md names the bytes the sources dispute and lists the checks an owner runs.
- Daemon: a device's PipeWire node name is spelled the way udev spells it, which a model with a colon in its name needs.

* Sun Sep 20 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.45-1
- Project: the test runner moves to Microsoft.NET.Test.Sdk 18.10.1. Nothing in the daemon, the mixer, the window, the terminal mixer or the plugin changed, so the packages behave exactly as 0.1.44 did.

* Sat Sep 19 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.44-1
- Mixer: XLR 2 and Aux In are shown only on a device that has them, which is the Wave XLR Pro. The daemon says per channel whether the active device can feed it, so the window, the terminal mixer and the Omarchy bar agree; the channel keeps its levels for when a Pro comes back.
- Omarchy: openxlr-omarchy-enable waits for the shell to finish its rescan instead of reporting the plugin as unknown, and reads the plugin id without jq.
- Docs: the readme says how to pick up an upgrade without rebooting.

* Sat Sep 19 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.43-1
- Omarchy: the mixer joins the Omarchy 4 bar as a shell plugin, openxlr.mixer. An XLR input shows its meter while it has had signal in the last ten seconds and stays, dimmed, when muted; beside them the first monitor output's feed has its own meter. The popout carries the terminal mixer's strips, channel sends and mix masters, and takes the OpenXLR skin matching the active Omarchy theme. An Arch package built on Omarchy carries the plugin and openxlr-omarchy-enable.
- Window: a continuous meter draws its lit part as one bar, so the zones no longer leave a notch or a seam where they meet.
- Window: the eleven Omarchy palette skins are built into the application, so every package carries them.
- Docs: every page is swept against main, and the install pages name Arch Linux, CachyOS and Omarchy where they named Arch alone.

* Sat Sep 19 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.42-1
- A terminal mixer, openxlr-tui: the whole mixer in a terminal over the daemon's socket, a desk of channel strips with stereo meters and level history, a matrix of every send, the hardware inputs, outputs, application routing, inserts, profiles and options; an insert opens the plugin's own editor or generated controls, and a picker adds plugins from the catalogue; it shares the window's skins and ships one for each Omarchy palette.
- Mixer: the per-route output levels shipped in 0.1.40 are gone; an output's feed names a mix or a sum of mixes, which PipeWire sums at unity.
- Daemon: a device connected through a fallback path, such as an XLR Dock driven through its config block, says so in the state, and the window shows the note in Options.
- Window: links to the manual open through the interactive process runner.
- Nix: the Windows bridge companion is compiled for the baseline x86-64, as the other packages' companions are.

* Fri Sep 18 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.41-1
- The XLR Dock connects when the kernel dropped its capture volume control: gain, mute and headphone volume each use the ALSA control when present and the dock's config block when not, and a control the block cannot reach is reported instead of failing the connection.
- The Windows bridge companion carries revision 2 so its packages and the Options window agree on the baseline x86-64 build.

* Fri Sep 18 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.40-1
- Any mix can feed the selected outputs, with a level per route in the new output matrix window, and extra PipeWire capture sources can be added as input channels.
- Desktop keys through the desktop portal: route the focused application, adjust or mute an output, and switch the enforced system output; the same actions on OpenDeck keys and dials.
- The daemon follows PipeWire registry events instead of dumping the graph every second, and falls back to a one-shot read while the subscription reconnects.
- The Windows bridge companion is compiled for the baseline x86-64 so an AUR build no longer faults in the plugin factory on AVX-512 machines.
- Focused routing needs gdbus (glib2).
* Thu Sep 17 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.39-1
- The original Wave XLR (MK.1) gets a WirePlumber rule that keeps its capture node running, so a playback stream opening first can no longer silence the microphone for the life of the capture stream. Same bug and same fix as the XLR Dock; the rule matches the MK.1 only.
- The daemon reads the default sink and source before any of its services start, so the default it defends after building the graph is the one the user had, not one WirePlumber moved to the card while the daemon switched its profile.
- The USB vendor interface is claimed before control transfers, which removes the kernel's "did not claim interface 3 before use" warning on the MK.1 and the XLR Dock.

* Thu Sep 17 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.38-1
- A channel or mix name holding an apostrophe or a double quote reaches PipeWire intact. The name was escaped for one of the two passes that parse a module argument, so an apostrophe ended the description there and dropped the properties after it: the sink lost its session priority, was flagged virtual and could suspend on idle. LV2 port symbols from a bundle's metadata are escaped in the filter chain like the plugin URI.
- A device that opens but answers every read badly is reopened after 2 seconds, doubling to 32 while the failures go on, instead of ten times a second with a USB helper process forked and killed each time. The MK.2 backends refuse a block answer shorter than the fields they decode.
- setInsertParam accepts only an insert in the chain and a control the catalogue declares for its plugin, as setInserts already did, and an insert keeps at most 256 control values on every path that adds one, a command or a saved file read back.
- The daemon reads its host configuration from its install directory rather than the working directory, so a settings file in the home directory cannot move the control API off the loopback address.

* Thu Sep 17 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.37-1
- A bundle that hangs the plugin scanner is remembered instead of being retried at every start, where it cost the whole 60 second deadline each time while the other plugins never appeared. It is asked again when the user installs, syncs or rescans, or when the bundle, the helper or the bridge changes. Output that does not parse is no longer kept as a success no rescan could clear, and a scanner that could not start stays retryable.
- Skipped bundles are named in Options with the reason and the time, and a folder the scan could not read is named under its own path, so an unreadable folder under a search root is accounted for instead of being passed over in silence.
- The native scanner prints the phase each scan reached, so a plugin that hangs after it has finished initializing can be attributed to creating the class, wiring the controller, asking about buses or probing widths. Those lines are kept only for a scan that failed.
- A linked folder reached twice under a search root is visited once, and an unreadable child folder no longer discards the plugins found elsewhere in the same root.
- The SUPPORT tile carries a switch for the deep Wine trace, which needed an environment variable and a daemon restart to turn on and the same again to turn off. It applies to the next Rescan and is not persisted, so a restart clears it.
- The daemon units ask for a memory-lock allowance, and the diagnostics archive carries the hard limit beside the soft one along with the loader variables that reach Wine. OPENXLR_PLUGIN_CLEAN_ENV drops the session's loader variables from a plugin launch for telling a plugin fault from something the session injected; it is off by default.
- Options sizes itself to its cards up to a cap and scrolls them inside it, so the window no longer grows to the height of a tall monitor as cards are added.
- Hardening along the plugin and file paths: the native host discards oversized output lines and keeps only the meter and parameter names the catalogue declares for its plugin, the scan cache rejects mismatched entries and bounds what it reads, a corrupt configuration backup is published atomically without overwriting what a link points at, and a layout save arriving after settings close is refused.

* Wed Sep 16 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.36-1
- The desktop's volume and OpenXLR's monitor volume stay in step, with the master gain applied once at each monitor sink. A 150% button next to MONITOR and next to each monitor mix opens an explicit boost range; while it is off the slider stops at 100%, and turning it off returns a boosted output to 100%. A boosted value arriving from the desktop opens the range on its own, and OpenDeck dials follow it instead of pinning at the top.
- A profile recall waits for the mixer to finish starting and writes the saved gain, so a recall no longer lands on a half-built mixer or leaves the locked gains at their boot values. A recall that arrives after the device has moved on is discarded, and one that fails leaves the current settings as they were.
- A device plugged in while a plugin rescan is running restores its last hardware state at once instead of sitting at its boot values, and changes made meanwhile are kept rather than dropped. Only a named profile still waits for the scan. A load that writes the device settings and then fails on the mixer half says so in its error.
- A single malformed entry in mixer.json no longer discards the whole file. The bad entry is dropped and the layout, the app registry, the overrides and the insert chains are kept, with the path and each dropped field logged. A file that cannot be parsed at all is copied to mixer.json.corrupt before the next save replaces it, so nothing is lost. Profiles still reject a bad file outright, because applying half a scene is worse than applying none, and the message names the condition that was hit and the profile it came from.
- A registered yabridge folder lists, enables and disables its plugins past the 200 plugin limit, which now applies only to a folder picked for installing. VST2 files no longer count toward it, and the manual describes that limit and the 10,000 directory entry budget in one place.
- Meters stay finite when a source emits an invalid audio sample. The sample contributes silence to its own channel and leaves the other channel and later valid frames untouched. Metering only; the audio sent to the outputs is not changed.
- Hardening along the file and plugin paths: files are created private and staging is cleaned only on failure, the scan cache and the scan logs are written atomically and an existing archive is preserved, the VST3 host validates its buffers and stream bounds, folder discovery is bounded before installation, and the daemon rejects a malformed insert and reports a failed plugin operation instead of answering as though it succeeded.

* Mon Sep 14 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.35-1
- Skins: the window's appearance is read from a named value set, and two ship. Material is the default and looks as the window always has; Deck dresses it in the OpenDeck visual language, with near-black faceplates, black caps whose lettering is backlit green when a control is on and red when something is muted or bypassed, console faders with a machined cap, indicator lamps in a bezel and meters that run green to amber to red across the scale.
- The skin picker is in Options, the choice is saved in ui.json alone, and switching repaints open windows without touching audio, routing or the layout; Reload reads the skin folders again without a restart.
- A skin is data: named values, a choice among the control appearances OpenXLR draws itself, and local images and fonts that are bounded and measured before they are read. It carries no markup and no code, reaches no file outside its own folder and makes no network request. The value list, a JSON schema and an example skin document the format for skin authors.
- The Applications window docks its add card and Close button to the bottom and scrolls the list above them, so a long list no longer pushes those controls off a window that cannot be resized.
- The system default output can follow the first selected MONITOR device. It is off unless chosen in Options, and it lets keyboard keys, media keys and the desktop applet move the same output the MONITOR slider does, including the other selected monitor outputs. A desktop that boosts past 100% sets the other outputs there too; the mixer's own slider and dial still stop at 100%.
- A monitor output that was asleep or unplugged when the volume changed is set as soon as it answers again, and relinking a device, including after a monitor feed or insert change, keeps the selected outputs at the volume the desktop set. Application routing and the Stream and Chat mix levels are unchanged.
- A Windows plugin imported into an OpenXLR-managed folder records what its link points at, so a source that was moved or deleted is reported as missing instead of being scanned again, and a cache entry follows the file it was made from.
- Options reports the memory-lock allowance the running daemon inherited and links to the memory-lock or editor-input fix that applies. It reads the limit only; no privilege and no system setting is changed.
- Elgato Noise Removal joins the De-Esser among the plugins that open with OpenXLR's generated controls by default, because its own editor can crash the plugin host when it closes or reopens; those two are the whole release list, the Elgato Compressor and every other plugin still open their own editor, choices made by hand are kept, and no audio processing changes.
- The whole output of a failed plugin scan is kept in a file under the cache directory: 256 KiB of standard error and 64 KiB of standard output per attempt, one file per bundle, 24 files and 4 MiB in all with the oldest deleted first. Diagnostics collects them by copying the files that exist, starting no plugin, scanner, bridge or Wine process, and redacting as the rest of the archive does.

* Sat Sep 12 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.34-1
- Options separates login startup, window behavior and software mixing into their own cards, with the audio notes next to the controls they describe and every saved preference preserved.
- The applications card carries Manage in its heading and drops the hint line, so more application cards fit at the same window width.
- Button labels lost their trailing ellipses and a mix's mute button now reads Mute; progress text and shortened names are unchanged.
- Native plugin editors drain the X11 events already queued after a round trip, so an editor resize is no longer left waiting for the next event.
- A VST3 editor is created only when it is asked for, which stops Elgato EQ aborting as the plugin is activated, and a plugin without an editor still says so.
- Registered Windows plugin folders are managed from the window: a folder is removed with the wrappers it brought, the catalogue refreshes itself, and importing one plugin registers that plugin instead of its siblings.
- Individual Windows plugins, their exclusions and their uninstallers are managed the same way, and a confirmed removal takes the plugin out of every insert chain that uses it while leaving unrelated plugins and profiles alone.
- Which plugins open their own editor is an editable rule list in Options, with the release defaults kept apart from your own overrides, the De-Esser defaulting to the OpenXLR controls, and availability updating as plugins come and go; the rules decide the editor only and change no processing.
- VST3 effects are offered by the channel layouts they actually support, probed as mono and stereo arrangements, so a compatible effect appears on the XLR inputs and an incompatible one is refused.
- A plugin installation that cannot start a helper reports the operating system's error instead of an unspecified failure.

* Fri Sep 11 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.33-1
- Closing the window to the tray waits for the close to complete, "Show mixer" restores a minimized window, and "Quit OpenXLR" exits while close to tray is on.
- The mixer follows the window width up to 1300 logical pixels and squeezes down to about 640, content scrolls when the window is short, mix cards wrap, and long plugin names are shortened with the full name in the tooltip.
- Tooltips sit against the control they describe and flip to the side of it that has room, so one near a screen edge no longer covers the button or takes the click meant for it.
- The window repairs its autostart entry only where a repair is needed and only once per installation path, leaving an edited command, a Hidden disable or a symbolic link alone, and Options keeps the previous preference when a change fails.
- Sends, mutes and saved settings survive failures: a send whose combine leg arrives late is applied when it does, a missing one is retried without being given up, settings are written at shutdown, a failed write is reported once, and a recalled profile sets only the sends it names.
- A plugin that stops passing audio is replaced the way a crashed one is, the plugin output the daemon reads is bounded, CLAP plugins are described from both bus layouts, and installing over a plugin already in place swaps in the new copy only once it is complete.
- Inserts resolve their plugin against everything installed, so a chain whose plugin did not fit in the bounded list still loads and reports, and that list now puts the plugins the saved chains use first.
- Bundles a scan could not read are named in install, sync and rescan replies and logged with their outcome and exit code, retained scanner output keeps its beginning and its end, and a cached CLAP or VST3 description is reused only while the helper that wrote it is the one asking.
- The daemon ends the Wine session a bridged plugin leaves behind once the last bridged insert stops and when the daemon stops, and the user service sends SIGTERM to the daemon alone, so a stop takes seconds instead of the service stop timeout.

* Wed Sep 09 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.32-1
- The inline N, B and cog buttons on the microphone strips and the mix cards are larger, with a minimum 24 by 24 target and accessibility names.
- The Options update check label keeps its note on its own row instead of wrapping one word.
- The Ubuntu source packages vendor the .NET runtime packs each series asks for, so a series whose builder bundles an older SDK restores offline.

* Wed Sep 09 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.31-1
- The Options window fits a 1080p screen: two columns that scroll, never taller than the screen it opens on.
- XLR 1 and XLR 2 open their inserts in the same window a mix uses, and their strips keep the short row with bypass and the plugin's own controls.
- A diagnostics archive carries the plugin catalogue the daemon sees, the Wine and bridge setup in effect, and the latest scan results.
- The manual explains where the Windows bridge comes from and how to build it yourself.

* Tue Sep 08 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.30-1
- CLAP and VST3 plugins run as inserts in the native host, beside LV2, and the picker marks each plugin with its format and filters by it.
- Plugins can be installed from the app instead of manually: pick a file or a folder and OpenXLR puts it where it looks.
- Windows VST3 and CLAP plugins run as inserts through yabridge. The packages can provide a pinned companion build of it, which on Wine 9.22 or newer is what makes a bridged plugin's editor answer the mouse at all.
- A plugin's own editor takes the mouse from the first click and keeps the size the plugin asks for.
- A device that keeps no settings is given its gain back when it connects even when the gain lock is set, so it no longer comes up at the gain its firmware chooses.
- The audio flow window shows inputs, channels, mixes and outputs in four columns with selectable signal paths.

* Mon Sep 07 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.29-1
- The native host runs the plugins that hand their heavy work to a background thread, which is how reverbs and convolvers build their impulse responses. Nine plugins on a typical desktop move from unhostable to hostable, and every installed plugin with an X11 editor can now be opened.
- A plugin's editor opens at the size the plugin wants instead of a fixed frame that clipped the larger ones, and the frame and the interface follow each other when either is resized.
- The cog on an insert row opens the plugin's own editor when one is running, and OpenXLR's generated controls otherwise. The switch that chooses the host moved onto the row beside bypass.
- The plugin host no longer appears in the list of applications to route, and a build that leaves it out now says so instead of blaming the plugin.

* Mon Sep 07 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.28-1
- A plugin's own editor opens on the instance that is processing audio: one insert at a time moves out of the shared filter chain into a host process that carries the plugin and its editor, chosen per insert and off by default. An editor that fails costs the editor and never the sound.
- The window is one per user: a second launch shows the running window instead of opening another.

* Mon Sep 07 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.27-1
- The daemon holds every OpenXLR sink at full volume and unmuted: a desktop applet or the session manager had turned all channel sinks on a user's machine down to 55 percent, which cut every mix 15 dB below the raw microphone.
- Inserts whose LV2 plugin URI contains a hash (the x42 plugins, for one) load again: PipeWire's argument parser reads the hash as a comment, so the daemon now escapes it.

* Mon Sep 07 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.26-1
- Wave XLR Pro: a reset to OpenXLR's baseline from Options, since the device keeps its own settings and has no firmware defaults to record: gain 30 dB on both inputs, every processing stage and phantom power off, headphones and aux level at half, the crossfade fully on PC; output routing and saved profiles stay.
- The device reset moved from the profile picker to Options under INTERFACE, where a slip cannot reach it.

* Sun Sep 06 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.25-1
- Editable mixer layout: application channels and virtual microphones are added, renamed, reordered and removed while audio plays, from the window's layout editor or the API; every change is saved before it is acknowledged, new channels start muted, ids stay stable across renames.
- The channel sinks feed the mix sinks by name pattern, so a new microphone grows its sends on its own and nothing that carries audio is rebuilt.
- pipewire-pulse's open-file limit: the daemon refuses an addition it has no room for and the package raises the limit with a systemd drop-in; the daemon rebuilds its graph after a pipewire-pulse restart, and only one daemon runs per user.
- Versioned HTTP API at /api/v1 on the session token, a commandResult for every command that carries a requestId, OpenDeck choices generated from daemon state.
- Hardening from a codebase evaluation: layout edits fail closed on late sends, a USB helper that cannot open its device is killed with a backoff, the token is replaced only once the daemon listens, per-user file accounting, monotonic deadlines.
- CI: warnings as errors, plugin tests, an OpenAPI shape check, an rpm recipe check and package content assertions; the manual has fixed anchors and a section on the open-file limit.

* Sun Sep 06 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.24-1
- Monitor A+B: an output can hear both monitor mixes summed, so one pair of headphones carries the desktop from A and a separately processed microphone from B; the Stream Deck feed key cycles A, B, A+B.
- libusb runs in a helper process; a hung USB transfer costs the helper, which is killed and started again, instead of a stuck thread in the daemon.
- The control API token is published only once the port is bound, so a process squatting the port never receives a usable one.
- The default-device defense stops with the daemon; LV2 catalog limits; every helper process bounded; more of the systemd sandbox on the unit.
- Avalonia 12.1.2; Dependabot, CodeQL and shell linting in CI; locked NuGet restores on every packaging path.
- Contributing guidelines, an agents brief, brand marks on the About links, support badges in the README.

* Sat Sep 05 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.23-1
- Interfaces without settings memory (Wave XLR, XLR Dock) get their last settings back on every connect, and can be reset to the firmware defaults recorded after a power cycle.
- Fedora COPR and Ubuntu PPA install channels; the README opens with the banner.
- Control API token: every client presents a per-session token first; update the window and the OpenDeck plugin together with the daemon.
- A device that hangs three USB transfers in one run is set aside instead of reconnected for ever; the window shows why.
- Mixer settings that cannot be written are retried and shown in the window instead of vanishing; monitor feed commands are validated.
- Private configuration files (0700/0600, UMask in the unit), deadlines on the control socket, bounded helper processes, quoted paths in generated units.
- Release assets carry SHA-256 checksums and a build provenance attestation; the build pipeline is pinned.

* Sat Sep 05 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.22-1
- Daemon watchdog (Carina Schoppe, PR #18): the packaged unit is now a
  systemd notify service with a 60 s watchdog gated on device and mixer
  progress, restart on failure with a start limit, and a graceful stop
  signal; a missing audio server degrades to device control instead of
  restarting.
- Update notice (Carina Schoppe, PR #23): Options, UPDATES offers a manual
  check against the project's releases and an opt-in daily check at
  startup; off by default, nothing is downloaded or installed.
- About window: a thanks line with a link to the credits, and a link to
  the new OpenXLR Discord server and subreddit, also in the README and the
  manual.
- README: logo, Discord and release badges, credits listing every merged
  and open pull request; roadmap brought to 0.1.22.

* Sat Sep 05 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.21-1
- Application routing: an app can be set to "ignore" in its dropdown; its
  streams go back to the system default output and stay wherever the
  desktop routes them, for headsets with separate game and chat sinks
  (issue #21). assignApp and assignStream accept the pseudo-channel.
- Submixer: the monitor mix is now two, Monitor A and Monitor B; each
  ticked monitor output picks which of them feeds it, so two outputs can
  hear different selections. New setMonitorFeed command and monitorFeeds
  state field; feeds are saved with the mixer and with profiles; the Pro's
  own jacks share one feed. Send rows show mix names.
- Window: the monitor output flyout no longer clips or scrolls sideways;
  the Applications window's scrollbar keeps off the Forget buttons; the
  About text lists the XLR Dock MK.2.
- Docs: manual, features, API and README updated; roadmap header at
  0.1.20; credits list every merged and open pull request.

* Sat Sep 05 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.20-1
- XLR Dock MK.2 verified on hardware: its vendor blocks live at the Pro's
  wIndex 0x0103 (the backend now takes the wIndex per model), every
  control confirmed, and one retry on the transient USB I/O error the dock
  returns while its audio interface streams, so the daemon no longer drops
  and reopens it.
- Profiles: an On connect picker marks one profile per device that the
  daemon recalls whenever the device connects fresh (daemon start, a
  replug or power cycle, a switch to it); the reconnect after a passing
  USB error does not count. New setRecallOnConnect command and
  recallOnConnect state field. With the submixer off a profile load
  applies the hardware half instead of failing.
- Docs: hardware support, README, roadmap, manual, features and API
  updated for both.

* Sat Sep 05 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.19-1
- Contributed fixes (Carina Schoppe, PRs #12 to #17): a stream's move is
  verified on the published sink before it is cached; consecutive
  pw-dump batches are folded by registry id; the window's daemon client
  is hardened (idempotent start and disposal, bounded connect and send,
  keepalive, shared catalog replies, 8 MiB message cap); state
  broadcasts are coalesced outside device callbacks; a Restart daemon
  button in the header runs off the UI thread; api.md names the command
  field correctly.
- The restart status line clears when the connection comes back.
- Docs revised for 0.1.14 to 0.1.18.

* Fri Sep 04 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.18-1
- Control API: commands are validated before they reach the mixer.
  Unknown channel or mix ids, uninstalled or unsupported plugins,
  undeclared parameter symbols, non-finite numbers and over-long strings
  or lists come back as errors instead of being silently ignored; each
  client has a command budget and at most 32 clients connect at once.
- Plugin inserts: LV2 plugins that need a host feature PipeWire's chain
  does not provide are hidden from the picker and refused by the daemon
  instead of failing at graph build.
- Diagnostics: USB serials are masked inside the hex vendor-block dump
  too (the XLR Dock's device-info block carries one).

* Fri Sep 04 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.17-1
- Application channels and the virtual microphones appear in desktop
  audio applets (KDE's, for one): the properties the daemon passed to
  PipeWire's null and combine sinks were cut at the first space, so the
  channels ran without their session priority and suspend-on-idle
  settings and carried the virtual flag applets hide. Every property
  now reaches the node; hardware input channels stay hidden.

* Fri Sep 04 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.16-1
- Daemon memory: workstation GC with a 256 MB hard limit, one PipeWire
  graph dump per sweep parsed from bytes, holder processes no longer
  retain their output. Resident size settles around 350 MB instead of
  climbing past 650 MB.
- Control API: a WebSocket handshake with a browser Origin from anywhere
  but localhost is refused; native clients are unaffected.
- Helpers run in the C locale, so a localised pactl no longer breaks the
  faders; meter reads stay frame-aligned; settings saves are serialized
  and flushed on shutdown; OPENXLR_MONITOR_OUTPUT wins over a saved list.
- Packaging: the sysctl drop-in that reserved port 37890 is gone (it
  replaced the kernel's whole reserved-port list); the daemon waits for
  a busy port instead. Release builds run the test suite.

* Fri Sep 04 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.15-1
- UI: starting minimized to the tray no longer shows the window and
  hides it a moment later, which left a hollow window frame at login on
  KDE Wayland (issue #11, reported by chromacurse). The window is never
  mapped until the tray asks for it.
- Docs: a roadmap (docs/roadmap.md) and a Credits section in the README.

* Fri Sep 04 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.14-1
- Wave XLR Pro: the headphone jacks always hear the Monitor mix. The
  jacks are fed by a mix inside the device; Wave Link on Windows can
  leave it without the USB return the Monitor mix streams on, so
  Headphones 1 heard nothing from the software mixer (issue #8). The
  daemon now asserts that membership whenever a jack is the monitor
  output, and the mic's zero-latency hardware path into the jacks
  follows the XLR 1 send's mute in the Monitor mix.
- UI: collapsed sections are remembered across restarts.
- Diagnostics: secrets are redacted as whole tokens only, so a numeric
  serial no longer corrupts the graph dump.

* Wed Sep 02 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.13-1
- Wave XLR (MK.1): the daemon no longer stalls when the once-a-second
  stream sweep piles up on itself (Michael Brooks, PR #7); helper
  processes are read with concurrent stdout/stderr draining and timeouts
  (Carina Schoppe, PR #4); a sweep failure is now logged at warning so
  diagnostics show why a microphone is unwired.
- Software ClipGuard is refused with a reason when swh-plugins is
  missing instead of breaking the microphone route; the UI and deck
  show it disabled (PR #4).
- Input and filter graph changes are transactional: the old microphone
  route stays until the replacement is up, and a failure rolls back
  (PR #4). Stereo-pair selection fixes for the Aux route and hardware
  outputs; a bounded WebSocket send queue; USB short reads are errors
  on the verified devices; USB serial numbers and identities are
  redacted in diagnostics; systemd sandboxing on the daemon unit; a CI
  workflow and an xUnit test project (PR #4).
- UI: a banner with a Restart button when the daemon is an older build
  than the window; the Flow window draws insert chains in the path.
- OpenDeck plugin: profile keys, lit while the profile is the last one
  recalled (the state reports activeProfile).
- Card-profile parking runs only for the Wave XLR Pro.
- Docs: a user manual (docs/manual.md); every document revised.

* Wed Sep 02 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.12-1
- Wave XLR MK.2: phantom power, ClipGuard and compressor exposed at the
  Pro's bit positions, which a tester's block dump matched; the other
  controls were verified on hardware by that tester (issue #2). The XLR
  Dock MK.2 shares the backend.

* Wed Sep 02 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.11-1
- A USB control transfer that never returns (a Wave XLR MK.1 unit hangs
  on every write, issue #6) no longer freezes the daemon and its API: the
  transfer fails after the libusb timeout plus 3 s, the device is dropped
  and reconnected after 10 s, and the fault (setup packet, payload,
  timing, libusb and kernel versions) is logged and included in the
  diagnostics archive.

* Wed Sep 02 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.10-1
- XLR Dock MK.2 (0fd9:00c7): registered on the Wave XLR MK.2 backend
  after a reported USB descriptor matched the MK.2's; udev rule added.
  Not yet run on hardware, testers wanted.
- UI: the daemon-at-login unit and the window autostart entry point at
  the package's bin/ wrappers when present, which the Nix layout needs.

* Wed Sep 02 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.9-1
- UI: "Start daemon at login" on packaged installs wrote a user unit with
  a build-tree ExecStart that does not exist, shadowing the packaged unit:
  the daemon ran until the next reboot, then failed with 203/EXEC in a
  restart loop. The option now enables the packaged unit instead, and a
  stale unit left by an earlier version is repaired the next time the UI
  starts.

* Mon Aug 31 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.8-1
- Mixer wiring pairs ports by channel and ignores duplicated port
  listings. A USB sink caught mid re-enumeration lists its ports twice,
  which used to produce a crossed link (right channel into the left
  speaker) on every selected monitor output.

* Mon Aug 31 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.7-1
- OpenDeck plugin: inserts on the deck. Keys toggle one insert's bypass
  (green in the path, red bypassed) or a whole chain; dials take any
  control of any insert, stepping along its own scale, with the bypass
  on the press. Choices are listed live from the daemon, and a key or
  dial follows its insert by id with a same-plugin fallback after a
  profile recall rebuilds the chain.
- Wave XLR Pro: the UCM profile parking now retries until the card
  settles, fixing a silent microphone after a reboot (at boot the USB
  device appears before the PipeWire card exists).

* Mon Aug 31 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.6-1
- Plugin inserts: LV2 plugin chains on each XLR input (mono) and on
  every mix (stereo), with a plugin picker, per-plugin control windows
  with grouped parameters and a Defaults button, and bypass LEDs. Saved
  with the mixer and recalled by profiles. Needs lilv; lsp-plugins-lv2
  is a good starter set.
- Submixer on/off toggle in Options: off leaves the sound card in its
  stock PipeWire layout and restarts the daemon in hardware-control mode.
- Wave XLR Pro: coexistence with an ALSA UCM split profile (experimental
  profile in packaging/ucm, manual install): the daemon parks the card
  on pro-audio while it runs and restores the split when it stops or
  switches device. Readable names for the raw multichannel nodes.
- Daemon: stop takes about a second instead of 30 (WebSocket loops
  observe shutdown); a busy API port is waited for instead of
  crash-looping, and the package reserves port 37890 from the kernel's
  ephemeral range.
- Mixer: input feeds heal when their source node vanishes.

* Sun Aug 30 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.5-1
- XLR Dock: 48V phantom power and headphone low impedance, reached over
  the original Wave XLR's protocol dialect (discovery credit: openwave
  PR #8) and verified on hardware.
- Wave XLR Pro: the firmware's ~13 s anti-thump mute around every 48V
  change is now shown as a settling hold with a live countdown on the
  mute button, released the moment the input goes live again.
- Mic filter nodes carry an explicit session priority so they can never
  win the default-device election.

* Sat Aug 29 2026 Emanuele Sparvoli <sparvoli@gmail.com> - 0.1.0-1
- Initial Fedora packaging, mirroring the tested AUR and Debian
  packages: framework-dependent .NET publish of the daemon and UI into
  /usr/lib/openxlr with wrapper scripts in /usr/bin, udev rule,
  WirePlumber capture-hold config, per-user systemd unit, desktop
  entry, icons and the bundled OpenDeck plugin.
