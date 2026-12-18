# Browser tab routing

The optional Chromium companion gives each HTTP or HTTPS tab a separate
entry in OpenXLR's Browser tabs window. Choose Music for YouTube and Voice
Chat for a Teams tab or PWA, for example. It supports native Linux installs
of Chrome, Chromium, Brave and Edge, starting with Chromium 116. Firefox and
the Flatpak build are not supported by this companion. Snap-confined
Chromium cannot launch a native host outside the snap; use a native browser
package for this companion.

PipeWire often calls every browser stream `Playback`. It can also combine
several tabs into one stream. OpenXLR therefore does not guess a tab from a
stream title or process id. The companion takes over audio from a tab that
you activate and plays it into the selected OpenXLR application channel.
It does not record an audio file. A call still uses the microphone chosen
in the browser or website. Check a real call's echo cancellation and delay
with your headset before relying on this for meetings. If selecting the output
or starting playback stalls, the companion reports a timeout and releases the
capture so you can retry.

### Playback volume

In OpenXLR's **Browser tabs** window, choose a channel for Teams and
activate the tab or PWA as usual. Select the volume button beside
its channel picker. The level takes effect once the companion routes that
tab. You can adjust two routed tabs independently even when they play
into the same channel. A volume change leaves the capture running.
Chromium's volume control in APPLICATIONS or **Manage** sets the shared
browser level, including installed web apps. The tab control adjusts each
captured tab relative to that shared level. If all tabs are quiet, check
the shared browser level in **Manage** or the desktop volume controls.

The main Monitor's **150%** option opens the application slider to 150%
and a routed tab's slider to 125% (about +5.8 dB). Older Chromium
companions are limited to 100%. The tab's volume popup shows when an
update is needed. The tab's level multiplies the browser's own level, so
OpenXLR keeps the two together at 150% at most: with the browser at 130%
a tab stops at 115%, and with the browser at 150% at 100%. A tab is never
held below 100% this way, and its saved level comes back when the browser
is turned down. The popup says when the browser's level is what holds the
tab lower.

The tab volume control follows the browser output selection switch as soon
as the daemon confirms the change.

Turn on **Remember volume for this website** to use the same level for
future tabs on that origin. This is separate from remembering a channel.
Without it, the edit applies to this tab until it closes, changes origin
or the companion's connection to OpenXLR ends.
**Reset** clears the tab's edit. When the volume is remembered, it clears
the website's saved level. The browser's normal playback level applies
when there is no volume preference. Update the browser extension and
OpenXLR together to see the tab volume control.

## Firefox

Firefox can use OpenXLR's browser-wide channel routing. Play audio in
Firefox, find it in OpenXLR's **Applications** section and choose a channel,
or select an OpenXLR channel as Firefox's output in the desktop audio
settings. This sends that Firefox playback stream to the chosen channel.

The repository's companion uses Chromium's `tabCapture` API and an
offscreen document for per-tab audio. Firefox has a different Manifest V3
background model and does not implement those capture APIs. Changing the
manifest does not supply that audio path. There is currently no Firefox
companion package. See Mozilla's
[WebExtension API compatibility](https://developer.mozilla.org/en-US/docs/Mozilla/Add-ons/WebExtensions/Chrome_incompatibilities)
and [background configuration](https://developer.mozilla.org/en-US/docs/Mozilla/Add-ons/WebExtensions/manifest.json/background).

## Install the companion

Install the companion from the
[Chrome Web Store](https://chromewebstore.google.com/detail/beeohanoffjpcofbjiiamkdammhcihaf)
in Chrome, Chromium, Brave or Edge, then pin its action if useful. Its id
is `beeohanoffjpcofbjiiamkdammhcihaf`, the only extension the native host
accepts. What it reads and where that goes is in
the [privacy policy](browser-privacy.md).

The Debian, RPM and Nix packages offer the Store listing to Chrome and
Chromium themselves. They install `beeohanoffjpcofbjiiamkdammhcihaf.json`
in `share/chromium/extensions` and `share/google-chrome/extensions` under
their prefix, naming the Chrome Web Store as the place to fetch it from.
On its next start the browser discovers those files and requests the
companion from the Store. Check `chrome://extensions` to confirm that it is
installed and enabled. Do not rely on an approval prompt: Chrome documents
[automatic external installation on Linux](https://developer.chrome.com/docs/extensions/how-to/distribute/install-extensions#linux).
On NixOS, the browser does not read those package directories.
Set `services.openxlr.chromiumExtension = true` together with
`programs.chromium.enable = true` to install it through the browser's
forced install policy, which the user cannot remove, or install it from
the Store page. The module refuses `chromiumExtension` without
`programs.chromium.enable`, and keeps your other
`programs.chromium.extensions` entries.

If you removed the companion, an upgrade does not
offer it again; install it from the Store page. The policy install shows
under `ExtensionInstallForcelist` in `chrome://policy`. Brave and Edge
need the native host copied by hand, as described below.

### Native messaging host

The packages also install the native messaging host the companion talks
to. Debian and RPM packages install `com.emaspa.openxlr.browser.json` in
`/etc/chromium/native-messaging-hosts` and
`/etc/opt/chrome/native-messaging-hosts`, pointing at `/usr/bin/openxlr`.
The Nix package generates both manifests with its store path, and the
OpenXLR NixOS module exposes them in those system directories. Restart
the browser after installing or updating the package.

For other browsers or source installs, copy `browser/native-host.json`
into the directory below as `com.emaspa.openxlr.browser.json`. OpenXLR
does not write a per-user manifest at runtime. A per-user manifest takes
precedence over the system one, so remove a stale copy or update its path.

| Browser | Directory under `~/.config` |
| --- | --- |
| Chrome | `google-chrome/NativeMessagingHosts` |
| Chrome Beta | `google-chrome-beta/NativeMessagingHosts` |
| Chrome Unstable | `google-chrome-unstable/NativeMessagingHosts` |
| Chromium | `chromium/NativeMessagingHosts` |
| Brave | `BraveSoftware/Brave-Browser/NativeMessagingHosts` |
| Edge | `microsoft-edge/NativeMessagingHosts` |

For example, for Chromium:

```sh
mkdir -p ~/.config/chromium/NativeMessagingHosts
cp browser/native-host.json ~/.config/chromium/NativeMessagingHosts/com.emaspa.openxlr.browser.json
```

Custom browser profiles and managed installations can use another
directory. The manifest's `path` must be the absolute path to your
installed `openxlr` executable. Its default is `/usr/bin/openxlr`.
Keep `allowed_origins` restricted to the extension id above. Restart the
browser after installing the host, or press Reconnect in the popup.

With Nix outside the NixOS module, copy the generated manifest from
`<package>/etc/chromium/native-messaging-hosts/` into the per-user directory.
Its path names that package's `bin/openxlr`; update the copy when changing
package versions.

The AUR `PKGBUILD` is maintained outside this repository. Its `package()`
function can install the same files for the `/usr/bin/openxlr` wrapper:

```sh
install -Dm644 browser/native-host.json \
    "$pkgdir/etc/chromium/native-messaging-hosts/com.emaspa.openxlr.browser.json"
install -Dm644 browser/native-host.json \
    "$pkgdir/etc/opt/chrome/native-messaging-hosts/com.emaspa.openxlr.browser.json"
install -Dm644 browser/external-extension.json \
    "$pkgdir/usr/share/chromium/extensions/beeohanoffjpcofbjiiamkdammhcihaf.json"
install -Dm644 browser/external-extension.json \
    "$pkgdir/usr/share/google-chrome/extensions/beeohanoffjpcofbjiiamkdammhcihaf.json"
```

### Load it unpacked

Use the companion of the same version as your OpenXLR installation. Each
release carries it as `openxlr-browser-<version>.tar.gz`, with
`SHA256SUMS-browser.txt` and a provenance attestation from
`release-addons.yml`; [release assets](releases.md) has the commands.
Extract it to a folder you keep, since the browser loads the extension
from there:

```sh
rm -rf ~/.local/share/openxlr/browser
mkdir -p ~/.local/share/openxlr/browser
tar -xzf openxlr-browser-<version>.tar.gz --strip-components=1 \
    -C ~/.local/share/openxlr/browser
```

1. Open `chrome://extensions`, `brave://extensions` or `edge://extensions`.
   Enable Developer mode, choose Load unpacked and select
   `~/.local/share/openxlr/browser`. From a checkout, select
   `browser/chromium` instead.
2. Check that its id is `beeohanoffjpcofbjiiamkdammhcihaf`. The public key in
   the manifest keeps this id stable across copies. No private signing
   key is shipped.

After an OpenXLR upgrade, run the same commands with the new release's
archive and press Reload on the extension's card.

`python3 -I tools/browser-extension.py <directory> --unpacked` writes that
archive. It is a tar.gz, not a zip, because OpenDeck offers every zip on
the latest release as a Stream Deck plugin. Without `--unpacked` the tool
writes `openxlr-browser-<version>.zip`, the package uploaded to the Store.
That zip leaves out the manifest's public key, which the Store refuses, so
an unpacked copy of it gets another id and the native host refuses it.

### Languages

The companion follows the browser's language. It ships in English, German,
Spanish, Italian, Filipino (Chrome's name for Tagalog) and Serbian (Cyrillic).
Chrome has no Cebuano, so a browser set to it shows English.

## Choose and activate a tab

1. In OpenXLR's APPLICATIONS card, press Browser tabs beside Manage. The
   button shows once the daemon supports browser routing. The window it
   opens holds the option and one row per tab, and says so when the
   companion has reported no tab yet. Enable individual browser tab
   routing at the top of the window. This
   suspends generic application routing for recognized Chromium browsers:
   OpenXLR stops moving their audio. Existing browser-wide assignments
   stay saved and resume when you turn the option off. Browser audio that
   has not been taken over plays where the browser or desktop puts it.
   That is often the Linux default, but not always: a browser already
   playing into an OpenXLR channel stays there, and the desktop can send
   a new browser stream back to the channel the browser last used. The
   browser keeps its assigned channel in the application list. The
   picker's tooltip says the assignment is on hold and names the channel
   the browser plays into now, refreshed on each stream sweep, including
   moves made in pavucontrol. Choosing a channel for the whole browser,
   from that list, an OpenDeck key or a desktop key, saves it for later
   and moves nothing while the option is on.
2. Allow output access once per browser profile. The companion opens the
   Output access page by itself right after it is installed, and until
   access is granted its popup says so, offers the page, and keeps Activate
   unavailable. Chromium requires microphone permission to reveal
   non-default output devices. Press the setup button to grant it; the
   companion immediately stops the temporary microphone stream and neither
   records nor forwards it.
3. Pick a channel in the tab's row in the Browser tabs window or in the
   popup. Check Remember website, Remember for this website in the popup,
   to save that origin's default. A tab-only choice leaves the
   site's existing default for other tabs intact. Forget website, Forget
   website default in the popup, removes the saved default and returns
   that tab to Browser default.
4. Press Activate in the tab's row in the Browser tabs window, or return
   to the audio tab, open the companion and press Activate this tab. A PWA
   without a toolbar can use the extension action shortcut, initially
   Ctrl+Shift+9. Change it in your browser's extension shortcuts page if
   another application owns it. Choosing a channel alone never starts
   capture.

   The browser lets the companion capture a tab only after you invoked it
   on that tab, with its toolbar button or its shortcut, and forgets that
   when the tab moves to another website. The companion is stricter.
   Activate in OpenXLR starts capture only on a tab where you pressed
   Activate this tab in the popup during this browser session, and only
   while the tab stays on that website. Such a tab comes forward with its
   window, routing starts and the row's light turns on. Use this to start
   a tab again after a daemon restart or after turning browser output
   selection off and on. Stop routing or Stop all routing in the popup
   takes this away from the tab, and so do closing the tab, moving it to
   another website and closing the browser.

   For any other tab the companion brings the tab forward and opens its
   popup there, which Chrome 127 and later allow, and the popup says
   OpenXLR asked to route the tab; press Activate this tab there. If the
   browser refuses that press, or cannot open the popup, the popup or the
   row says to click the OpenXLR icon on the tab or press the shortcut,
   then Activate this tab. The row reads Starting in the browser while the
   companion works, then names the step left for you, and clears when
   routing starts, when the companion reports an error, or after two
   minutes.
   An older companion ignores the request; the row then returns to its
   usual text after ten seconds.
5. While active, channel changes in either place reroute that tab. Other
   active tabs keep their own channel. Stop, closing the tab, navigating
   to another origin, disabling browser output selection or losing the
   daemon connection releases the takeover. Normal browser playback can
   then resume. Reconnection restores the list but does not restart
   capture.

### Active routes in the popup

The toolbar badge counts the tabs currently routed through OpenXLR. The
popup lists them even when the tab you opened it on is not routed. Each
entry shows the tab's title and current channel. Choose its title to
bring that tab and its window forward, or **Stop routing** beside it to
release just that tab.

**Stop all routing** releases all tab captures and the offscreen audio
document. It also cancels pending activations, including a popup activation
still waiting for the browser to identify the current tab. If a tab moves to
a different website, reopen the popup on that site to activate it. A second
activation leaves a running capture in place. Website channel defaults stay
saved. Each tab needs explicit activation to start again after a stop.

Control requests already waiting when the daemon connection is lost are
discarded, rather than replayed after reconnection. An old error cannot
replace the new connection's status. The latest tab metadata is kept and
registered again so the list remains current; retry a refused channel
choice after the connection returns.

A same-origin page change keeps the tab's selection. A different origin
uses its own saved default. A late assignment from the previous website is
refused instead of changing the new website's routing. After restarting the
browser, website defaults remain, but each tab needs Activate this tab in
the popup again.
Deleting a channel moves its remembered website defaults to the fallback
application channel, just like application assignments. Tab-only choices
for the deleted channel return to Browser default.
OpenXLR supports up to eight
active tab takeovers and 128 listed tabs per browser connection, with up
to eight connections and 128 saved website defaults. Private browsing,
browser settings pages and non-HTTP(S) URLs are excluded. A tab whose
host name holds a character such as `*`, `!` or `&` is left out of the
list too, because OpenXLR cannot store its address in the form the browser
uses. The other tabs stay listed and routable.
The daemon also limits each command to 64 KiB. Long tab metadata can reach
that limit before 128 tabs; the popup reports it instead of sending a
partial list. Close some tabs and reconnect to publish a smaller list.

If outputs cannot be enumerated, a channel is missing or an output label
is ambiguous, activation is refused without taking over audio. Renaming
an already matched channel preserves its output-device binding. A removed
output, a failed reroute or a failed output lookup stops only the tabs it
affects. When a device change overlaps a switch to another output, the
companion waits for the switch and checks the resulting output again.
Losing the previous output does not stop a tab whose new output is available.
A damaged saved output choice is reset the next time that channel
picks an output. The companion does not keep retrying a failed capture or
native host in the background; correct the problem and activate or
reconnect explicitly.

## Privacy and removal

The companion sends the current tab list to the local native host: tab id,
bounded title, HTTP(S) origin and routing status. The URL field is reduced
to its origin, excluding its path, query and credentials. Page titles come
from the website and are not redacted on their way to the daemon; a title
can itself include a name or link. Shared daemon state includes a title
only while the tab is capturing or has an assigned channel. Other titles
are empty, and the UI labels those tabs by origin. Origins remain available
so every eligible tab can be selected and assignments can reject stale
navigation. All authenticated clients, including HTTP clients, receive
this reduced list. Title-only changes are coalesced to the latest title on
a one-second timer; identical lists do not trigger state broadcasts.
Navigation, tab additions and removals, capture and error changes are
published immediately. The daemon keeps live tab ids and titles
in memory and saves only the remembered website channels and volumes, by
origin, in machine settings, outside profiles. A manually collected diagnostic archive
includes the current tab list without its titles. It keeps the origin of
each tab routed to a channel and masks the origin of tabs left at the
browser default. Its copy of `mixer.json` includes the remembered website
channels and volumes. Review it before sharing.
No tab audio is sent through the control API or stored by the companion.

The host accepts only tab registration, channel assignment and the browser
output preference. Towards the browser it passes the daemon's state, its
own error messages and OpenXLR's requests to activate a tab, each request
for a tab id and origin the companion itself registered. The companion
starts capture for such a request only on a tab you activated in its popup,
as step 4 of [Choose and activate a tab](#choose-and-activate-a-tab)
describes. It authenticates using the existing local daemon client
and does not expose unrelated daemon state to the browser.
Web pages cannot call this host through the extension.

To remove the companion, stop its active tabs, remove it in the browser's
extension page and delete only the native host manifest you installed.
Turn off browser output selection in OpenXLR to resume generic browser
routing. Remembered website defaults can be forgotten from their tab
entries before removing the companion.
