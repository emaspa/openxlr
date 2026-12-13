# Hardware support

The controls OpenXLR exposes, with recorded hardware verification kept
separate from implementation status. An unavailable control may exist in
the device but have no mapped OpenXLR command. See the final section for
the checks that still need an owner. A microphone or interface of another
brand works in the mixer without hardware controls; see
[Other microphones and interfaces](#other-microphones).

| Device | USB id | Status |
|---|---|---|
| Wave XLR Pro | `0fd9:00b4` | exposed controls verified on hardware, the microphone EQ on the unit included; raw capture verified on XLR 1; ducking on the unit accepted by ear on the headphone jacks, keyed by XLR 1, with its presets (custom values not yet heard), and XLR 1 and XLR 2 as keys together taken by the unit in hardware mixing; hardware mixing (experimental) heard on Headphones 1 and the USB Aux port, two jacks on two feeds not yet, with the maximizer per mix measured on the Aux mix; the compressor and expander on the unit coded at the Wave:3 MK.2's layout, not yet checked |
| XLR Dock | `0fd9:00a6` | exposed controls verified on hardware |
| Wave XLR | `0fd9:007d` | core controls verified on hardware by community testers on two units (0.1.13); ClipGuard and the mic/PC crossfade coded from another project's map, not yet checked with OpenXLR |
| Wave XLR MK.2 | `0fd9:00b6` | exposed controls verified on hardware by a community tester; the microphone EQ on the unit verified on hardware; from firmware 1.0.15 raw capture, the LED ring, the meter and status blocks and the unit's gain lock measured on the desk; the compressor and expander on the unit coded at the Wave:3 MK.2's layout, not yet checked |
| XLR Dock MK.2 | `0fd9:00c7` | MK.2 backend with bank detection; exposed controls verified on the original 0x0103 unit, and the microphone EQ on the unit verified on firmware 1.0.15; the compressor and expander on the unit coded at the Wave:3 MK.2's layout, not yet checked |
| Wave:3 | `0fd9:0070` | coded from public protocol research; on the maintainer's unit every control writes and reads back, and the gain, mute, the monitor balance and the desktop volume controls are verified |
| Wave:3 MK.2 | `0fd9:00ca` | the Wave XLR MK.2's backend; on the maintainer's unit gain, mute, headphone volume, the crossfade, the microphone EQ, the low cut, the compressor and voice tune on the unit are verified, the compressor and expander settings on the unit are written and read back, ClipGuard is mapped from the XLR MK.2; phantom power is not exposed |
| Wave:1 | `0fd9:006e` | the Wave:3's backend under the Wave:1's id; an owner's two archives showed the Wave:3's block, firmware line and desktop volume mirror, and the gain, mute and headphone volume writes taking effect; ClipGuard and the mix are not yet confirmed |
| Wave Neo | `0fd9:0098` | a backend of its own, mapped from the maintainer's unit and Wave Link captures; gain, mute, the touch mute, the headphone level and the mute light's brightness are verified there, the light after a replug included |

## USB access

The udev rule ([packaging/70-openxlr.rules](../packaging/70-openxlr.rules))
grants the logged-in user access to the nine product ids above. Every
backend opens its device through libusb and claims the vendor-specific
interface 3 before the first control transfer, both when libusb runs in
the daemon and in the USB helper process. No kernel driver owns that
interface on any model in the family, so nothing is detached. The Wave
Neo is the exception: it has no vendor interface, its interface 3 is HID
and belongs to usbhid, so nothing is claimed for it and its requests go
to the device as the recipient ([Wave Neo](#wave-neo-0fd90098)). A claim
that fails closes the handle, says why on stderr and reports the device
as not opened. A device that opens but fails a state read is dropped and
reopened after 2 s; the wait doubles on each failed read that follows,
up to 32 s, and a read that succeeds resets it.

## Wave XLR Pro (0fd9:00b4)

Vendor block protocol decoded and documented in
[wave-xlr-pro-protocol.md](wave-xlr-pro-protocol.md): config blocks for
both XLR inputs, headphone block, the jacks' mix and output selectors, and
the commit block every selector write needs.

| Control | State | Notes |
|---|---|---|
| Gain 0 to 80 dB, mute (per XLR input) | verified | both inputs, independent structures |
| Low cut, expander, voice tune + strength | verified | per input. The low cut also shapes the zero-latency path to the jacks: on 2026-10-31, switching it off raised 25 to 70 Hz of the room noise by 7.0 dB alike in XLR 1's USB capture and in the jacks' mix (AUX8, AUX9), which followed the USB capture at a flat -21 dB with coherence 1.0 |
| Phantom 48V, ClipGuard, compressor | verified | ClipGuard is an inverted byte in the protocol. The firmware mutes the input for about 13 s around every 48V change (anti-thump) and unmutes it itself; the UI counts the hold down on the mute button |
| Headphone volumes x2, low impedance | verified | independent jacks |
| Zero-latency microphone path | measured on the unit | block 0x0001 byte 12 bit 0, XLR 1's membership in the mix the jacks play, at the level in byte 0. On the desk unit (firmware 1.0.14, 2026-10-30, the mix's capture stream against XLR 1's) the bit put the microphone in the mix and byte 0 set its level in half-dB steps (`00` with the Monitor return, `f4` 6 dB under, `c8` 28 dB under, held at +12 dB), and a level write applied without a commit or a stream restart. OpenXLR used to drive byte 0 as a Mic/PC crossfade and byte 13 bit 1 as this path; that bit is the Aux mix's USB stream, which an owner's unit held at -60 dB, so the microphone was missing from the jacks. The daemon now opens bit 0 at the level the Monitor send would play and clears byte 13 bit 1 with the Monitor return. That level follows the output volume below 100%, which acts on the Monitor mix's USB stream and not on the path, and keeps the 7.94 dB the unit takes from that stream (protocol notes section 16), as Wave Link does. Taking the 7.94 dB off as well was heard on the desk on 2026-11-02 and left the voice inaudible under music at equal faders. The Pro shows no crossfade. Not yet checked by ear. XLR 2's path is byte 12 bit 1 at the level in byte 1, measured the same way on 2026-10-31 with a microphone on XLR 2 (absent clear, 0 dB set, 6 dB down at `f4`), and the daemon drives it as it drives XLR 1's |
| Physical output routing | verified | HP1, HP2, Line Out, USB Aux; verified by listening on both jacks |
| A feed of its own on each jack | beta | each distinct jack feed streams on its own USB pair into its own section of block 0x0001: the first on pair 1 and section 0 (selector `1e`), the second on pair 2 and section 18 (`1f`), the third on pair 3 and section 54 (`21`), with the pair's cell at -21 dB, the level byte 98 gives section 0. Probes on the desk unit showed each jack plays the section its selector names with no commit, two jacks play two sections at once, and a pair's cell and membership apply live (protocol notes, sections 16 and 18). Two jacks on two feeds by ear, the levels matching on the capture streams, and sections 18 and 54 put back as they were are not yet checked on hardware |
| Hardware mixing, the unit building the jacks' mixes | experimental, heard on one unit; in Options (AUDIO), the terminal mixer and the API | each channel streams on a USB pair of its own and the unit builds each jack's feed from the faders in its section, with byte 98 at 0 dB and the jacks' levels lowered in the same write (see [hardware mixing](api.md#hardware-mixing)). Built on the probes of protocol notes sections 15 to 19, tested against a modelled unit and a private PipeWire server. On the desk unit (firmware 1.0.14, 2026-11-04, headphones on Headphones 1) the voice and music kept the balance the faders give, faders, mutes, a paused stream and the output volume acted in the unit with no dropout, the mode came back after a replug and a daemon restart, and leaving it put block 0x0001 back byte for byte. A profile recalled in the mode once played the jacks 21 dB above the profile's level; that is fixed and the fix is not yet heard. Two jacks on two feeds are not yet heard |
| Hardware mixing, the Aux mix in the unit | experimental, heard on one unit | while the USB Aux port is on, the unit builds the Aux mix in section 36 from the channels' pairs and its own inputs, Aux In left out; the port's selector stays `20`, which plays section 36 in daily use. Pair 5 no longer carries the computer's Aux mix in the mode and is a channel pair, so eight channels fit. Tested against a modelled unit and a private PipeWire server. On the desk (2026-11-04) a MacBook recording the USB Aux port heard the voice and the music, and the music ducking under the voice |
| Hardware mixing, processed microphones and the cue pair | experimental, heard on one unit | a unit input with software processing (noise removal, the voice changer, a software EQ, inserts, the soft low cut, ClipGuard, Mic setup) plays its channel back to the unit on a free USB pair, and the unit's mixes take it from there instead of the raw input, in the same block write that clears the raw input; soundboard auditions play on the next free pair, a member of the jacks' sections only. The probes measured the 7.94 dB loss on every pair but 5, which the desk's layout gives to a processed XLR 1. Tested against a modelled unit and a private PipeWire server. On the desk (2026-11-04) XLR 1 with DeepFilterNet played on return pair 5, switching the processing off went back to the raw input with no click, and a soundboard audition played on Headphones 1 and not on the USB Aux port |
| Ducking per channel in hardware mixing | heard on one unit, with the presets | the unit ducks each chosen channel's pair in the section of each ducked mix it builds (a jack's feed, or the Aux mix in section 36), keyed by XLR 1, with the presets in every block 0x0008 entry (protocol notes section 16, probe P5: fields work in every section and the depth is per entry; the unit's own inputs are ducked by their tap field instead, two rows down). Tested against a modelled unit and a private PipeWire server. On the desk (2026-11-04) a voice on XLR 1 ducked the music's pair on Headphones 1 and in the Aux mix the MacBook recorded |
| USB Aux input level + lock, aux return | verified | return routing latches at stream open; the daemon bounces the stream |
| Line In on a channel of its own | measured on the capture source | on the desk unit (firmware 1.0.14, 2026-10-25) the raw capture source has 18 channels, and a source playing into the Line In jack arrived on AUX6 and AUX7, apart from USB Aux on AUX4 and AUX5. The Line In channel takes AUX6 and AUX7 and is shown only on that 18-channel layout. Listening to it through OpenXLR's channel is not yet checked on hardware |
| Line In gain, 0 to 40 dB | beta | block 0x0004 byte 76, which matches the centre pair of the ALSA capture volume (20 dB on the desk unit). The unit takes 0 to 80 dB, but an owner reports hiss above about 20 dB and that Wave Link limits it to 20 dB, so OpenXLR writes no more than 40. A unit set higher elsewhere reads back its own value. A write changes that byte alone, like the XLR gains. Writing it from OpenXLR and hearing the change are not yet checked on hardware |
| Line In level lock | measured on the unit | block 0x0004 byte 77 bit 3, beside the USB Aux lock at bit 2. On the desk unit (2026-10-26, block writes from a probe with the daemon stopped) the unit ignored Line In gain writes through its ALSA control while the bit was set and took them once it was clear, a write of the block still applied while it was set, and the USB Aux lock did not hold Line In. OpenXLR writes the bit the same way, as it writes the gain, with every other byte as read; toggling it from OpenXLR is not yet checked on hardware |
| Raw capture, XLR 1, XLR 2 and Line In | verified on XLR 1; XLR 2 and Line In checked by register | block 0x0001 bytes 94, 95 and 97, bits 0 and 1. On the desk unit (firmware 1.0.14, 2026-11-11, an expander held at 24 dB of reduction on speech) XLR 2's capture at `00` tracked the meter of the input before the processing, and at `01` to `03` sat about 30 dB under it; Line In at `00` arrived as it does, at `02` after its ducker (40 dB down while ducked), at `03` silent. Byte 96 changed nothing on USB Aux's capture and is never written ([section 23](wave-xlr-pro-protocol.md#23-the-capture-taps-of-xlr-2-usb-aux-and-line-in-desk-probe-of-2026-11-11)). Driven by OpenXLR on the desk unit (2026-11-11): XLR 1's capture lost the unit's compressor and Voice Tune (13.6 dB lower on room sound), the microphone's EQ, compressor and expander moved to this computer and back, the setting came back after a daemon restart, turning it off put `02` back, and the mixes' own input taps did not change. The unit's mute silenced the raw capture. XLR 2 and Line In had no source then, so only their bytes were checked. Whether ClipGuard acts before the tap is not measured |
| Maximizer per mix, and a mix's own level and mute, in hardware mixing | measured on the desk unit | byte 14 of each section is its maximizer's amount, 0 to 100, with the bypass in the membership's bit 12, and bytes 100 to 105 of block 0x0001 are the level and mute of sections 18, 36 and 54 ([section 22](wave-xlr-pro-protocol.md#22-section-levels-mutes-and-maximizers-desk-measurements-of-2026-11-11)). Driven by OpenXLR on the desk unit (firmware 1.0.14, 2026-11-11), with section 36 building the Aux mix alone and a 1 kHz tone read on its capture pair: a mix volume of 0.5 lowered the capture by 18.0 dB and the mute took it to digital silence; amount 50 raised the tone by 10.0 dB and 100 by 19.5 dB, the reduction meter read 8.5 dB on a hotter tone, and amount 0 read back as bypassed and dry. The mix volume acts before the maximizer. Switching to software mixing and back left every section byte as it was. The maximizers of sections 0, 54 and 72 follow section 18's pattern and are not measured. The check read the section's capture pair; the greyed **Max** button on a summed mix and the slider in the UI were not part of it |
| Meters on the unit | checked on the desk unit | block 0x0002, 150 bytes, read only: the reductions of the five maximizers, the twelve duckers, the expanders, the compressors and Voice Tune, 35 stereo levels and the levels at the four outputs ([section 21](wave-xlr-pro-protocol.md#21-the-meters-in-block-0x0002)). On the desk unit (firmware 1.0.14, 2026-11-10) a 1 kHz sine at -20 dBFS on a pair read `50` on that pair's channels, and each ducked entry read the configured 24 dB. The daemon reads the block only while a client takes the meters and the unit runs ducking or builds mixes in hardware mixing. From it come the ducking reduction meter, the meter of each mix a section builds alone and each running maximizer's reduction. The expanders', compressors' and Voice Tune's bytes are read for diagnostics only, and the diagnostics archive carries the block decoded |
| Line In kept out of the jacks' hardware mix | beta | block 0x0001 byte 12 bit 3, Line In's membership in the mix the jacks play, read from the section layout. An owner's unit held it set (byte 12 `e8`), so the Line In jack reached Headphones 1 in hardware beside the Line In channel in Monitor A: raising the send doubled it, and muting it left the jack audible. The daemon clears that bit with the Monitor return while a jack is a monitor output. Hearing the doubled path go is not yet checked on hardware |
| Ducking on the unit, keyed by XLR 1 | verified on the jacks and the USB Aux port | blocks 0x0008 and 0x0001 as Wave Link 3.5 writes them (captures of 2026-10-21). A desk probe (2026-10-23) found that the unit ducks a pair only when both bits of its field are set; with both set the jacks dipped by the configured depth, on the feed OpenXLR uses, with a test tone as the key. The daemon now writes both bits, and on the desk (2026-10-23) a voice on XLR 1 ducked the music on Headphones 1 at each amount and speed, with no dropout when switching ducking or its side. XLR 2 does not trigger it, and a muted XLR 1 still does. Each block 0x0008 entry holds a key mask, one bit per source, and Wave Link never clears a bit, so a unit it used can carry XLR 2 as a key too (USB captures and the unit's meters, 2026-11-10). OpenXLR writes the setup's keys on the entries it ducks and clears every other key. On the desk unit (firmware 1.0.14, 2026-11-10) with XLR 1 as the key and the Aux mix ducked, each ducked entry read the configured 24 dB on the unit's meters, and turning ducking off cleared every mask and field the setup wrote. On 2026-11-02 a MacBook recording the USB Aux port heard it dip by the configured depth at the same moments as the mix's USB stream, so the unit runs ducking on the Aux mix as well. A custom sensitivity, amount or speed goes into the same bytes, but only the three presets of each have been seen on the unit, and nobody has yet heard a custom value on hardware |
| Ducking keyed by several sources, and the unit's inputs ducked | two input keys taken by the unit; the rest checked by register or not at all | the key mask in each block 0x0008 entry is a union, the loudest set source keying, and an input's tap field at `11` in a section ducks it there ([section 20](wave-xlr-pro-protocol.md#20-ducking-keys-and-the-input-taps-2026-11-10)): confirmed in captures for XLR 1 and XLR 2 as keys and as ducked inputs, and Music on a pair as a key. OpenXLR writes the union of the setup's keys on every entry it ducks and puts the inputs among the chosen channels after the ducker in each ducked section. USB Aux and Line In as ducked channels follow the same layout with no capture showing them. On the desk unit (firmware 1.0.14) in hardware mixing, with XLR 1 and XLR 2 as keys and Aux the ducked mix, the unit took the setup: the ducked pairs' entries read key mask `03 00`, their fields in section 36 read `11`, the dip was heard on the unit's output, and turning ducking off put every mask back to `00 00`. XLR 2, USB Aux and Line In as ducked inputs were checked by their field at `s+15`, not by ear. A channel on a USB pair as a key has not run on a unit from OpenXLR |
| Reset to OpenXLR's baseline | verified | the device keeps its settings, so the reset writes a known set (gain 30 dB, everything off, levels at half) instead of recorded firmware defaults |
| Microphone EQ on the unit, firmware 1.0.14 or later | verified | both inputs, captured from Wave Link 3.5 on firmware 1.0.14; the encoder reproduces the captured writes byte for byte. Used on the maintainer's unit and by other owners. On the desk a +12 dB bell at 5 kHz written from OpenXLR read +12.3 to +12.7 dB on the raw USB capture, and software mode left the capture flat. The EQ also shapes the zero-latency path to the jacks: on 2026-10-31 a -12 dB high shelf at 1.5 kHz cut 4 to 10 kHz by 10.5 dB alike in XLR 1's USB capture and in the jacks' mix captured on AUX8 and AUX9, which followed the USB capture at a flat -21 dB with coherence 1.0 with the EQ on and off. On older firmware, or when the version or the EQ fields cannot be read, both inputs' EQ runs in software. Band gain is written -12 to +12 dB only, not measured beyond; a band past that runs that input's EQ in software |
| Compressor and expander settings on the unit, firmware 1.0.14 or later | inferred, not checked | the Wave:3 MK.2's fields in each input's struct, XLR 1's at bytes 3 to 17 and XLR 2's at 41 to 55 ([layout](wave-xlr-pro-protocol.md#compressor-and-expander-on-the-unit)), holding the same factory values on firmware 1.0.14 (an owner's unit and the desk unit). OpenXLR drives them as the Wave:3 MK.2's, behind the EQ's firmware gate and only when both inputs' fields hold values the unit takes. Not yet checked by ear |

The [microphone EQ](api.md#where-the-eq-runs) runs on the Pro from
firmware 1.0.14, the version Wave Link 3.5 ran on in captures 16 to 20 of
2026-10-21. A newer version is allowed; an older or unreadable one leaves
the EQ to software. Block 0x0004 holds each input's EQ in the MK.2
family's layout, XLR 1's in its struct at offset 0 and XLR 2's at 38. The
switch is bit 0 of byte 2, or byte 40 for XLR 2, beside ClipGuard's
inverted bit 2. Four five-byte bands follow at 18 to 37, or 56 to 75, each
holding flags, gain in quarter decibels, frequency in hertz and the Q
byte. The idle block decoded to Wave Link's saved EQ on both inputs. Wave
Link switched each input's EQ on by writing that one bit and wrote band
2's gain and frequency live during a drag. Every write read back on the
next poll with no 0x0003 commit.

Wave Link sends the commit on its own timing, which looks like a save for
standalone use, so OpenXLR sends none with an EQ write. Nobody has checked
yet whether an EQ written without it survives a power cycle; OpenXLR
writes its own EQ again at every connect anyway. Wave Link left this Pro
with both inputs' EQ on and band 2 at +12 dB. On connect OpenXLR writes
each microphone's own EQ over that, or switches it off where the EQ runs
in software or the strip is bound to another source. The diagnostics
archive carries block 0x0000 and both inputs' EQ decoded. The maintainer
and other owners use the EQ on the unit, and on the desk +12 dB at 5 kHz
read +12.3 to +12.7 dB on the raw USB capture, with software mode leaving
it flat.

The Pro's mix maximizer is driven in hardware mixing, on a mix the unit
builds alone ([protocol notes, section 22](wave-xlr-pro-protocol.md#22-section-levels-mutes-and-maximizers-desk-measurements-of-2026-11-11)). The
channel booster has no mapped OpenXLR control. Elgato describes both, and
ducking, as running on the device: a maximizer per mix, a booster worth up
to 12 dB above the normal ceiling on any input, and ducking that lowers the
other mixes while you speak and is applied per mix.

Ducking comes from captures of Wave Link 3.5 on Windows, firmware 1.0.14. Block
0x0008 holds twelve entries, one per hardware input and USB playback pair,
with the key threshold, depth, attack, release and a key mask, and each
of the five mix sections of block 0x0001 holds a 2-bit field per USB pair.
Wave Link sets the high bit of a ducked pair's field in the first three
sections only, the two at 54 and 72 untouched. The daemon writes those
three and the one at 54, where a third jack feed plays. With XLR 1 loud the unit
lowered the ducked pairs by the configured depth with no host write. The
daemon can write the same bytes, without the commit block, on the pairs
OpenXLR streams to: 2/3 for the jacks and Line Out, 4/5 and 6/7 for a
second and third jack feed, 10/11 for the USB Aux
port. A first desk test saw the unit's meters lower pair 2/3 while XLR 1
was loud and the headphones stay level: the daemon set the high bit of
each field alone, and the unit ducks a pair only when both bits are set.
With both bits set the jacks dipped by the configured depth on the path
OpenXLR feeds them through, so the daemon writes both and the unit runs
ducking on the jacks and the USB Aux port when the setup fits. Captures
of 2026-11-10 and the unit's meters showed that each entry holds a key
mask with one bit per source. Every set bit is a live key, and Wave Link
never clears one. OpenXLR
writes the setup's keys on the entries it ducks and no key on the others,
so a key Wave Link left behind, often XLR 2, no longer ducks anything.
The unit runs a setup keyed by any of its inputs, or in hardware mixing
by a channel on a USB pair, and lowers its own inputs among the chosen
channels by putting their tap after the ducker. On the desk unit XLR 1
and XLR 2 ran as keys together in hardware mixing and the inputs as
lowered channels were checked by their fields; a channel on a USB pair as
a key is not yet run on a unit, and USB Aux and Line In as lowered
channels have no capture behind them.
Details are in the
[protocol notes](wave-xlr-pro-protocol.md#11-ducking-captures-of-2026-10-21),
and the probe in
[section 12](wave-xlr-pro-protocol.md#12-the-mix-sections-and-the-jacks-desk-probe-of-2026-10-23). The MK.2
models, the Wave:3 MK.2 included, have no ducking. They run a four-band
equalizer on the device, the Wave XLR MK.2 and the XLR Dock MK.2 from
firmware 1.0.15 and the Wave:3 MK.2 from its firmware 0.2.3, switched on
by a master enable bit, and OpenXLR's microphone EQ runs there on those
units, as Wave Link 3.5 does
([findings](mk2-eq-findings.md), and the MK.2 section below). The full hardware mix matrix is also
unfinished.
Elgato's [Pro feature guide](https://www.elgato.com/us/en/explorer/products/wave/wave-xlr-pro-give-your-setup-superpowers/)
distinguishes those onboard effects from VST processing on the computer.
OpenXLR exposes Voice Tune and the other DSP controls listed above; its
plugin inserts run in the Linux audio graph.
The [hardware effects capture guide](hardware-effects-capture.md) lists
the per-model captures needed to map the remaining onboard controls.

## XLR Dock (0fd9:00a6)

The Stream Deck+ module. It has no onboard voice-processing DSP: Wave
Link is its processing host on Windows. On Linux OpenXLR drives gain,
mute and headphone volume through the kernel's standard ALSA controls
and provides the DSP host-side in the submixer. Phantom power and
headphone low impedance live in firmware registers the kernel does not
expose, reached over the original Wave XLR's protocol dialect.

| Control | State | Notes |
|---|---|---|
| Gain 0 to 75 dB | verified | analog preamp; confirmed by level measurement. Through the standard ALSA control, or through the gain word of the dock's config block on a unit whose card lacks that control (see below) |
| Mute, headphone volume | verified | standard ALSA controls, with the same config block fallback |
| Low cut 80 / 120 Hz | software | PipeWire high-pass in the mic path; response measured with test tones as second-order |
| ClipGuard | software | post-ADC hard limiter at -3 dB, measured with test tones; needs `swh-plugins` and cannot repair analogue/ADC clipping. If the plugin is missing, the control is disabled and the current mic route remains live |
| Gain lock | software | the daemon rejects all gain changes while set; the dock has no physical dial to bypass it. The gain the dock is given back on connect is not a change and is written even when locked, since the dock forgets it at every power cycle |
| Phantom power | verified | byte 6 of the dock's config block over the original Wave XLR's protocol dialect. Identified by [openwave PR #8](https://github.com/rikkichy/openwave/pull/8) on the MK.1 against its 48V LED; confirmed here with a condenser microphone on the dock's XLR. Wave Link does not write it for the dock |
| Low impedance | verified | byte 33 of the same config block, verified by listening on the dock's headphone jack |
| Device info block (0x000A) | read | 51 bytes; carries the unit's USB serial in ASCII from offset 35, so the diagnostics exporter masks it in the hex dump |
| Hardware sidetone | unmapped | no control path found in the byte sweep; this does not establish whether the hardware supports it |

The config block follows the original Wave XLR's layout: gain as a Q8.8 dB
word at offset 0, mute at byte 4, phantom at byte 6, headphone volume as a
signed Q8.8 word at offset 9, low impedance at byte 33. One dock in the
field, the same product and firmware revision 2.10 as the unit verified
here, answers the capture volume's range query with a maximum no higher
than the minimum. The kernel then drops the 'Mic Capture Volume' control
and the card carries only the two switches and the playback volume. The
block reads the live register, and with a microphone attached the capture
level moved by the same 70 dB whether gain was set through ALSA or through
the word, and an ALSA write shows up in the block at once. On such a unit
the daemon drives the missing control through the block and says so in
its journal on connect and in the UI's Options → Audio → INTERFACE.
Each control uses one path only, because the
kernel caches mixer values and would not see a block write behind its
back. A control the card lacks while the USB handle is not open (the
udev rule not yet applied) is reported unavailable and left out of the
capabilities; the dock stays connected and the journal names the control.
The diagnostics dump lists the path of each of the three controls.

Kernel behaviour: the kernel starves the dock's capture endpoint when
playback to it starts first, and the mic records silence. OpenXLR
ships a WirePlumber rule
([packaging/50-xlr-dock-capture-hold.conf](../packaging/50-xlr-dock-capture-hold.conf))
that keeps the capture source always active, so playback can never
start first.

## Wave XLR (0fd9:007d)

The original MK.1. Its class protocol was documented by the
[openwave](https://github.com/rikkichy/openwave) project, and community
testers have run OpenXLR against two units. A daemon stall reported on
one of them ([issue #6](https://github.com/emaspa/openxlr/issues/6))
turned out not to be the USB write, which completes in milliseconds,
but the daemon's stream sweep starving its own clients; fixed in
0.1.13 by the reporter's own change ([PR #7](https://github.com/emaspa/openxlr/pull/7)).

Kernel behaviour: the same full-duplex ordering bug as the dock. In the
pro-audio profile the MK.1's capture and playback nodes share one node
group, and a playback stream opening first leaves the mic recording
silence for the life of the capture stream. OpenXLR ships a second
WirePlumber rule
([packaging/52-openxlr-mk1-capture-hold.conf](../packaging/52-openxlr-mk1-capture-hold.conf))
that keeps the MK.1's capture source always active. The rule matches
the Wave XLR's node name; the Pro's nodes carry a different vendor
string and are not touched. The Debian, RPM and Nix packages install
it; a source install copies it by hand. A
community tester found the bug and verified the rule on their unit.

The same rule makes the MK.1's input the clock of the audio graph, and
the XLR Dock's and the Wave:3's rules do the same for theirs. Off the
pro-audio profile WirePlumber gives a USB input a `priority.driver` of
2100, or 2109 on an analog profile, and the highest number in a graph
drives it. On one owner's machine an Elgato 4K X capture card at 2109
drove the graph, the Wave XLR at 2100 followed it resampled, and its
microphone garbled until the card left the graph
([issue #474](https://github.com/emaspa/openxlr/issues/474)). The rules
give the unit's input 2200, above those inputs and below the 2600 of a
pro-audio input such as the Wave XLR Pro's; a unit on pro-audio keeps its
2600. On that owner's machine a user copy of the MK.1 rule moved the clock
to the Wave XLR; whether the microphone and the card's audio both stay
clean with it has not been confirmed yet.

The MK.1's ALSA card carries 'Mic Capture Volume', 'Mic Capture Switch'
and 'PCM Playback Volume', the controls a desktop's sound settings and
WirePlumber's restore at login act on. The kernel caches their values and
never reads them back from the interface. An owner's archive showed the
card's capture volume, which spans 0 to 75 dB, cached at about 74 dB while
the config block read 48 dB. The backend keeps the card's two levels in
step with the block much as it does on the Wave:3: a gain or headphone
level changed in the block (the dial, a write from OpenXLR) goes to the
card on the next poll, and every half second a headphone level changed on
the card goes into the block. The gain only goes from the block to the
card. Each control's range is read from the card at connect, and a
control the card lacks or reports with an empty range is left alone.

The mute is not synced. On an MK.1 the card's 'Mic Capture Switch' and
'PCM Playback Switch' are one switch in the firmware. An owner turned the
playback switch on with `amixer` and the capture switch came on with it.
Releases 0.2.3 to 0.9.9 copied the mute pad to the card, so a tap on the
pad silenced the headphones too
([#975](https://github.com/emaspa/openxlr/issues/975)). The mute now stays
in the config block. Those releases could leave the capture switch off,
and WirePlumber restores it off at login, so the backend turns a switch it
finds off at connect back on once. The diagnostics dump's `alsa` line
says when it did. Whether the MK.1's firmware
applies a gain written through the card, as the XLR Dock's does, has not
been checked on an MK.1. Without its card, or without `amixer`, the
interface is still driven, and the diagnostics dump gives the reason on
its `alsa` line.

| Control | State | Notes |
|---|---|---|
| Gain, mute | verified | community tester; scale is 256 raw units per dB ([openwave PR #8](https://github.com/rikkichy/openwave/pull/8) measured it on the shared protocol) |
| Headphone volume, low impedance | verified | community tester |
| Phantom 48V | verified | config byte 6, found by [openwave PR #8](https://github.com/rikkichy/openwave/pull/8) against the MK.1's own 48V LED; the same byte is verified on the XLR Dock. Confirmed by a community tester on a MK.1 after the first run |
| Desktop volume controls | coded | the card's gain and headphone level kept in step with the config block, as on the Wave:3; the mute switch is left out because it also switches the headphones ([#975](https://github.com/emaspa/openxlr/issues/975)); see above. Not yet checked on an MK.1 |
| ClipGuard | coded | config byte 5, 0x01 on, which a unit reads at power-on. From [wavexlr-linux](https://github.com/paulherter/wavexlr-linux), whose author tested it on an MK.1; not yet checked with OpenXLR. Taken as hardware, so the submixer's limiter is not offered |
| Mic/PC crossfade | coded | config bytes 12 and 13, a Q8.8 percent word for the microphone's share of the headphones, 0 (the computer alone) at power-on, from the same project. Mapped to the crossfade as on the Wave:3, half a percent per crossfade unit. Not yet checked with OpenXLR. A last-settings snapshot or profile saved before OpenXLR read these two bytes leaves them as the unit has them |
| Hardware low cut | unmapped | Wave Link exposes it; its offset is unknown. The submixer's low cut is offered instead |
| Save settings to hardware, LED colours | unmapped | OpenXLR restores its last observed settings on connect instead of issuing Wave Link's hardware-save operation |

Elgato's [Wave XLR settings guide](https://help.elgato.com/hc/en-us/articles/4404228579853-Elgato-Wave-XLR-Wave-Link-Settings-Overview)
documents a separate hardware-save action. OpenXLR's `retainsSettings: false`
capability describes its restoration policy, not an absence of device memory.
A hardware low cut configured in Wave Link may remain active; OpenXLR
cannot currently read or disable it. The same project reads byte 28 as a
gain lock flag the firmware only stores; OpenXLR's gain lock is its own
and leaves that byte as read. The XLR Dock shares this block's layout but
has no ClipGuard or direct monitor in hardware, so it cannot confirm
bytes 5 and 12.

## Wave XLR MK.2 (0fd9:00b6) and XLR Dock MK.2 (0fd9:00c7), verified

Decoded from USB captures of Wave Link, using the Pro's protocol family
at its own address. On 2026-09-02 a community tester
([issue #2](https://github.com/emaspa/openxlr/issues/2)) ran OpenXLR
0.1.10 against a Wave XLR MK.2: the daemon connected, all three blocks
read at the expected lengths (38, 2 and 6 bytes), and every exposed
control changed the device, with the device's own gain mark following
the software and the physical dial reflected back. The settings block's
bytes 1 and 2 follow the Pro's per-input structure (bit 1 phantom, bit 7
compressor, byte 2 = 0x04 for ClipGuard off); those three controls were
exposed at the Pro's positions in 0.1.12 and the same tester confirmed
each of them works. Firmware 1.0.15 moved ClipGuard: Wave Link writes
0x10 in byte 2 for ClipGuard off and 0x04 for the unit's gain lock, so
OpenXLR switches 0x10 from that firmware and drives 0x04 from its own gain
lock, which also clears a 0x04 an earlier release left there.

The XLR Dock MK.2 for the Stream Deck+ is built on the same Wave FX
platform (80 dB gain, phantom, ClipGuard 2.0, onboard expander, voice
tune and compressor). Elgato also lists an EQ. From firmware 1.0.15 both
MK.2 models run it on the device: Wave Link 3.5 writes it there, the Wave
XLR MK.2 was heard applying it on its own, and OpenXLR's microphone EQ
runs there too. On the dock's firmware 1.0.0 Wave Link ran it on the
computer ([findings](mk2-eq-findings.md)). Its `lsusb -v` dump
([issue #1](https://github.com/emaspa/openxlr/issues/1)) shows the same
five interfaces as the Wave XLR MK.2, including the vendor-specific
interface 3 that carries the control protocol. Interface 3 has two
alternate settings. Setting 0 has no endpoints, every control transfer
below goes to it, and OpenXLR never leaves it. Setting 1 adds an
interrupt IN endpoint `0x84` and an interrupt OUT endpoint `0x02`; the
author's unit reports them as 204 and 404 bytes. Wave Link 3.5 selects
setting 1 and streams the microphone to the computer and the processed
result back over those two endpoints, then runs its effects in its own
plugin host. Run against one on
2026-09-05: the blocks have the MK.2 layout (0x0004 input settings,
38 bytes; 0x0005 headphones, 2 bytes; 0x0001 crossfade, 6 bytes) but
the firmware serves them at `wIndex 0x0103`, the Pro's bank, and stalls
the MK.2's `0x0203`. A later owner report describes the reverse: a
`0fd9:00c7` unit stalled at `0x0103` and returned all three expected
blocks at `0x0203`; using that bank restored control on OpenXLR 0.1.45.
The September 20 Omarchy diagnostics confirm repeated settings-block
stalls while ordinary PipeWire audio remains available. They do not
contain successful alternate-bank reads, so that part remains owner-reported.

Nothing in the descriptors tells the two revisions apart. Both report
`bcdDevice 2.10`, the rest of the descriptor matches, and neither the
interface numbers nor the strings map to the high byte of `wIndex`, so
the backend has to ask the device. It probes `0x0103` first, then
`0x0203` only if a block stalls or answers short. Detection writes
nothing and accepts a bank only after all three blocks fill a 38, 2 and
6 byte read. That is evidence, not proof. A longer block truncated to
the requested length answers the same way.

The bank follows the firmware. On 2026-10-20 the author's dock answered
at `0x0103` on firmware 1.0.0, and at `0x0203` after Wave Link updated it
to 1.0.15, the bank the Wave XLR MK.2 uses on the same firmware
([findings](mk2-eq-findings.md#the-docks-update-to-firmware-1015)). That
fits the owner report above, whose firmware version is not known. The
probe should therefore select `0x0203` on an updated dock and name it in
the connection note. Read from Linux after the update, every block at
`0x0103` stalls and every block at `0x0203` answers, which is the case
the probe's fallback handles, and the daemon drives the updated dock,
its EQ included. The update re-enumerates the dock as a bootloader with product id
`0x00c8` while it flashes.

Other USB errors keep their normal failure handling. The selected bank
stays fixed until disconnect, and the backend detects it again on
reconnect. The connection note names the alternate bank, and names both
banks when neither answers; the ordinary bank adds no note. A dock that
answers on neither bank stays open on `0x0103`, so the reads report what
the firmware does and diagnostics can still dump the blocks. Automated
transport tests cover both variants; the automatic probe still needs an
owner run on each physical variant.
There is no commit block (0x0003 stalls) and writes take effect at
once. Gain, mute and headphone volume were cross-checked against the
kernel's ALSA controls for the card, which mirror the feature units:
every write showed up there and read back from the block. Blocks
0x0000 (117 bytes, with the serial and a firmware build string), 0x0002
(21), 0x0006 (17) and 0x0016 (51 on firmware 1.0.0, 61 on 1.0.15) exist
too; those are the lengths Wave Link asks for. Block 0x0000 bytes 5, 6
and 7 are the firmware version as major, minor and patch (`01 00 0f` is
1.0.15) on both MK.2 models. Blocks 0x0002 and 0x0006 are decoded on the
Wave XLR MK.2 ([below](#mk2-meter-status)); the rest of those blocks is
not decoded yet.

Switching phantom power off makes the dock's firmware set the mute bit
(settings byte 1 bit 0) by itself and clear it 12.5 s later, seen on
firmware 1.0.15 with Wave Link; the Pro does the same for about 13 s. The
daemon's 15 s phantom settling window covers that hold, which has not
been checked from Linux on the dock yet. The update to 1.0.15 also
switched phantom power on for the author's dock, so check it after an
update.

The backend asks for the three blocks at those lengths. An answer
shorter than the block but long enough for the offsets in use (11 bytes
of the settings block, both headphone bytes, the first crossfade byte)
is decoded as it is, and the diagnostics dump shows the length the
firmware answered; an answer shorter than that is refused as a failed
read.

| Control | State | Notes |
|---|---|---|
| Gain, mute, low cut, expander, voice tune + strength | verified | Wave XLR MK.2: community tester, reads and writes. Dock: all of them on the author's unit |
| Headphone volume, low impedance, crossfade | verified | Wave XLR MK.2: community tester. Dock: all three on the author's unit (the mic leaves the direct monitor at the PC end of the crossfade) |
| Phantom 48V, ClipGuard, compressor | verified | at the Pro's bit positions; community tester, 0.1.12. Dock: phantom confirmed with a condenser mic going silent when switched off, ClipGuard and compressor by ear. From firmware 1.0.15 ClipGuard off is byte 2 bit 0x10 and 0x04 is the unit's gain lock, read from Wave Link's writes on a Wave XLR MK.2 on 1.0.15; the dock on 1.0.15 is driven the same way, not yet captured. Older firmware keeps 0x04 for ClipGuard off |
| Gain lock | software, and on the unit from firmware 1.0.15 | the daemon rejects gain changes while set. From firmware 1.0.15 it also sets the unit's own lock, byte 2 bit 0x04, as Wave Link does, and reports it as `unitGainLock`. Measured on a Wave XLR MK.2 on 1.0.15 on 2026-11-10: with the bit set an ALSA capture volume write left the gain at 37 dB while ALSA went to 30, without it the gain followed ALSA, and a write of the block's gain byte still applied with the ALSA control following. OpenXLR's lock owns the bit. It is set or cleared with the lock and brought to it at every connect, so a lock set in Wave Link is cleared while OpenXLR's is off, and ClipGuard writes keep it. The dock on 1.0.15 is driven the same way and has not been checked. On older firmware and on an unread version 0x04 is ClipGuard off and the lock stays in software. Whether the unit's lock also holds the Wave XLR MK.2's dial is not checked, so the UI still offers the lock only to release it there |
| Microphone EQ on the unit, firmware 1.0.15 or later | verified | four bands and a switch in the settings block, written whole per change as Wave Link 3.5 writes it; the encoder reproduces 67 of Wave Link's captured writes byte for byte. The dock's filters were measured from Linux against the software EQ's curves, within about 1 dB for every type, and OpenXLR runs the EQ on the unit. On older firmware, or when the version or the EQ fields cannot be read, the EQ runs in software. Band gain: the Wave XLR MK.2 applies -20 to +20 dB, measured on the desk on 2026-11-11 (a 703 Hz bell read +21 dB at +20 and -19 dB at -20 on the USB capture); the dock is written -12 to +12 dB only, not measured beyond, and a band past that runs the microphone's EQ in software |
| LED ring, Wave XLR MK.2 on firmware 1.0.15 | desk-measured | block 0x0016: the ring's and the level meter's brightness and the ring's colour in each dial mode, [below](#mk2-led-ring). The XLR Dock MK.2 is not driven |
| Compressor and expander settings on the unit | inferred, not checked | the Wave:3 MK.2's fields at bytes 3 to 17 of the settings block ([layout](wave-xlr-pro-protocol.md#compressor-and-expander-on-the-unit)), which a Wave XLR MK.2 on 1.0.15 holds with the same factory values. OpenXLR drives them as the Wave:3 MK.2's, behind the EQ's firmware gate and only when the fields hold values the unit takes. Not yet checked on either unit |
| Raw capture, Wave XLR MK.2 on firmware 1.0.15 | verified on the desk unit | block 0x0001 byte 4, bits 0 and 1: `00` the microphone before the processing, within 1 dB of the input meter; `01` and `02` after it, 23 to 24 dB down with the expander held at 24 dB (desk, 2026-11-11). Driven by OpenXLR as an additional interface (2026-11-11) the capture lost the unit's low cut (7.2 dB more below 60 Hz against 1 to 4 kHz) and came back processed when it was turned off, and the unit's mute silenced it. The dock and the Wave:3 MK.2 were not measured and do not offer it ([findings](mk2-eq-findings.md#the-usb-capture-tap-in-block-0x0001)) |

Every exposed control listed above was confirmed on the dock on
2026-09-05, the DSP ones by ear through the monitor mix and phantom with a condenser microphone.
The [microphone EQ](api.md#where-the-eq-runs) runs on the unit from
firmware 1.0.15, read from block 0x0000 bytes 5 to 7 at connect and shown
in the state's `device.firmware`; its layout in the settings block is in
the [findings](mk2-eq-findings.md#the-equalizer-in-block-0x0004). Wave
Link 3.5 leaves that EQ on when it quits, so a unit it has driven can
reach OpenXLR with it running. On connect OpenXLR writes the microphone's
own EQ over it, or switches it off on an input whose EQ runs in software.
The diagnostics archive carries block 0x0000 and the EQ decoded from the
settings block.

<a name="mk2-meter-status"></a>
### Meters and status on the Wave XLR MK.2

Measured on the desk on 2026-11-10 with a Wave XLR MK.2 on firmware
1.0.15 and a mono microphone, by reading the two blocks while talking,
staying silent, plugging the microphone and the headphones in and out,
and changing the unit's settings. Both blocks are read only.

Block 0x0002, 21 bytes, the meters. A level byte is -4 times the level in
dBFS, `f0` the floor (silence); a reduction byte is 4 times the reduction
in dB. With the mono microphone each left and right pair read equal.

| Bytes | What it reads |
|---|---|
| 0, 1 | the input, before the unit's processing |
| 2, 3 | the headphone output: the monitor mix less the headphone attenuation, about 11 dB at the desk's setting |
| 4, 5 | the USB recording level, what the computer receives |
| 6, 7 | not identified |
| 8 to 10 | the expander: reduction, key level, output level. The reduction reached the configured range (24 dB) in silence and read 0 while talking. Its output is the compressor's key |
| 11 to 13 | the compressor: reduction, key level, output level. The reduction read 0.25 to 0.75 dB only near full scale with the threshold at -12 dB, and the key level moved more slowly than the input peak |
| 14 | not identified |
| 15, 16 | after the unit's processing |
| 17, 18 | after the insert return, equal to the USB level with nothing inserted |
| 19, 20 | the monitor mix, 6 dB under the input with the crossfade at its centre |

The compressor's make-up gain (6 dB on the desk) showed as the USB level
6 to 8 dB over the input.

Block 0x0006, 17 bytes, the status.

| Bytes | What it reads |
|---|---|
| 0 | bit 0 a microphone is plugged in, bit 1 headphones are plugged in |
| 1, 2 | stayed 0 at a 0 dBFS input with ClipGuard on; not identified |
| 10 to 13 | 48000, the sample rate, little endian |
| 14 | bit 0 set by any write to the unit and cleared about 10.5 s later, while the unit stores its settings |
| 15, 16 | the microphone detection, little endian: about 55 to 70 with a microphone plugged in, 373 without |

From firmware 1.0.15 the daemon reads block 0x0006 with each poll and
reports bit 0 and bit 1 as the state's `micConnected` and
`headphonesConnected` ([API](api.md)). It reads block 0x0002 only
while a client watches the compressor's and expander's levels, which then
come from bytes 8 to 13 ([API](api.md#compressor-and-expander)). The
diagnostics archive carries both blocks, raw and decoded. On older
firmware OpenXLR reads neither. The XLR Dock MK.2 and the Wave:3 MK.2 answer blocks of the
same lengths, which have not been checked against these layouts, so
OpenXLR reads neither block on them.

<a name="mk2-led-ring"></a>
**LED ring.** Block 0x0016 holds the Wave XLR MK.2's LED ring: 61 bytes
on firmware 1.0.15, read and written whole at the unit's bank, `0x0203`.
A write applies at once and reads back. Measured on the desk on 2026-11-11
on a Wave XLR MK.2 on firmware 1.0.15, with the owner looking at the unit
while each field was written:

| Bytes | What the unit showed | Factory value on the desk unit |
|---|---|---|
| 0 | brightness of the ring's steady display: `08` visibly dim, `ff` full. The moving level meter kept its brightness | `ff` |
| 1 | nothing at `08`, muted, unmuted and while turning the dial in each mode | `ff` |
| 2 | brightness of the moving microphone level meter on the ring | `ff` |
| 11 to 14 | the ring's colour while the dial sets the gain | `00 00 00 ff` |
| 19 to 22 | the ring's colour while the dial sets the headphone level | `00 00 00 ff` |
| 27 to 30 | the ring's colour while the dial sets the mix | `00 00 00 ff` |

A colour is four bytes in the order blue, green, red, white: `ff 00 00 00`
showed blue, `00 ff 00 00` green and `00 00 ff 00` red, and the factory
`00 00 00 ff` is white. Writing the three slots at once showed blue, red and
green in the three modes as written. The mute button's lights did not
change with any of them. The other four-byte slots (from bytes 3, 7, 15, 23
and 31 on), bytes 59 and 60 and byte 1 were not tested.

OpenXLR drives bytes 0 and 2 and the three colour slots on a Wave XLR MK.2
whose firmware reads 1.0.15 or later and whose block answers all 61 bytes
at connect, and writes every other byte back as it read it
([`setLed`](api.md#led-ring)). A brightness is written from `08` to `ff`.
`#ffffff` writes the white LED alone, as the factory value; any other
colour writes the red, green and blue bytes with white at `00`. Mixed
colours follow from the three channels and were not looked at on the
unit. The XLR Dock MK.2 has the block too and is left alone until it is
measured, as is the Wave:3 MK.2. The diagnostics archive carries the
block on a Wave XLR MK.2.

## Wave:3 (0fd9:0070)

The USB condenser microphone with a headphone jack, not an XLR
interface. The backend, `src/OpenXLR.Core/Devices/Wave3Device.cs`,
takes every protocol fact from three public sources and names the
source on each line. One user ran a quick test on their own unit before
0.1.49: OpenXLR found the microphone, and gain, mute, headphone volume
and the monitor balance answered from the UI.

The maintainer has had a unit since 2026-10-19 (firmware 1.2.4, API
5.4) and ran the checks that need nobody at the microphone, with the
daemon driving it as an additional interface beside a Wave XLR Pro.
Each write was read back twice, in the daemon's state and in the raw
config block read over USB with the daemon released. "Written and read
back" in the table below means the byte changed, held after the daemon
let go, and the kernel's card followed. Nobody has yet watched its LED
ring, turned its dial or listened on its headphones, and a replug is
still owed; the checklist at the end of this page lists those steps.

- [rikkichy/openwave](https://github.com/rikkichy/openwave/blob/main/docs/protocol.md):
  an implementation that runs on the hardware and has users. Where it
  and a schema reading differ, it wins.
- [LukasParke/wave3-research](https://github.com/LukasParke/wave3-research):
  live probing of one unit (API 5.3) from Linux, with descriptor and
  PipeWire dumps. Its "firmware 0.3.7" is bytes 6 to 8 of the device
  info block, which read `00 03 07` on two units with different firmware.
- [zhgmx/LibreWave](https://github.com/zhgmx/LibreWave/blob/main/docs/protocol-evidence.md):
  a 16-byte config schema for API 5.3 and 5.4, not run on hardware by
  that project.

They agree on the transport: the original Wave XLR's class-request
dialect (read 0xA1/0x85, write 0x21/0x05, wIndex 0x3303) with a 16-byte
config block at wValue 0 and a device info block at 0x000A.
wave3-research found that vendor-type requests stall and that a block
scan with them rebooted the unit into its DFU product id 0x0071, so the
backend sends class requests only, and only for those two blocks. On the
layout they agree on the gain (a Q8.8 dB word at 0, 0 to 40), the mute
(byte 4), ClipGuard (byte 5), the headphone level (a signed Q8.8 dB word
at 7, -60 to 0), the headphone mute (byte 9) and the dial's target (byte
12). openwave writes the monitor balance as a Q8.8 percent word at 10 on
the hardware, LibreWave's schema reads it the same way, and
wave3-research reads byte 11 as the dial's mix value, which is that
word's integer byte; the backend writes the word as the crossfade.

Three bytes are read differently by the sources and touched by none of
the backend's setters. Byte 6 is the low cut in LibreWave's schema;
openwave has no code path that reaches it on any device and keeps its
low cut as a filter in the capture chain, and wave3-research wrote it
and saw no effect. The low cut on the Wave:3 is the submixer's, by
design, not as a fallback. Byte 15 is a gain lock in LibreWave, a device
policy that ignores the host's volume requests, and the LED brightness
in wave3-research. Bytes 13 and 14 are the ring's blue and a second,
software monitor mix in wave3-research and unnamed in LibreWave. Every
write reads the block, changes one field and sends all 16 bytes back, so
those bytes, and 2 and 3, are retransmitted with the values read and
never changed by OpenXLR. No value is snapped to a grid: openwave writes
arbitrary raw values on the hardware, so the firmware needs none, and a
grid would swallow the Stream Deck's five-unit crossfade ticks.

| Control | State | Notes |
|---|---|---|
| Gain 0 to 40 dB | verified on hardware | Q8.8 word at 0. On the maintainer's unit a gain written with the dial on headphones read back in the block (30 dB as `1E 00`), and going from 40 to 20 dB lowered the recorded noise floor by 20 to 22 dB. openwave reads and writes it there; wave3-research logged the same word following the dial in each of its modes and says host writes are ignored, which neither firmware 1.2.4 nor a Wave:1 bears out. The backend trusts the word while the dial is on gain, where both agree, remembers it, and reports that while the dial is elsewhere; until the dial has been on gain once since the connect, it reports the word as openwave does. A gain it wrote with the dial elsewhere counts once the block reads the word back, which a Wave:1 owner's archive showed the firmware doing; a firmware that drops the write reads back the dial's word and changes nothing |
| Mute | verified on hardware | byte 4, with the card's 'Mic Capture Switch' following; an owner on firmware 1.2.4 confirmed the capacitive pad and dial changes reaching PipeWire in under one second over more than four cycles ([#488](https://github.com/emaspa/openxlr/issues/488)). The ring colour is not yet checked |
| ClipGuard | written and read back | byte 5; taken as hardware, so the software limiter is not offered. Whether it audibly catches a loud signal is not yet checked |
| Headphone volume -60 to 0 dB | written and read back | signed Q8.8 word at 7 (-30 dB as `00 E2`, -12.5 dB as `80 F3`), with the card's 'PCM Playback Volume' following, written truncated toward zero as openwave does ("matching the firmware setter's int()"). openwave lets the word go down to -128 dB; the kernel's control and wave3-research's class range stop at -60, and so does the backend |
| Direct monitor balance, as the crossfade | verified on hardware | Q8.8 percent at 10, half a percent per crossfade unit, shown as the Mic and PC crossfade (0 to 200). The word runs the other way from the crossfade: 0 percent is the computer alone and 100 the microphone alone. None of the sources states the direction; an owner settled it by ear on 2026-10-18, when the straight mapping put all computer audio at the slider's microphone end, and the backend mirrors the scales since |
| Headphone mute | read | byte 9, in the state as `hpMute`. wave3-research saw the firmware assert it when the level reaches its floor; a level written above the floor releases it, so the jack cannot stay silent with nothing in OpenXLR to release it. No control sets it |
| Low cut | software | the submixer's high-pass, by design; byte 6 is carried as read |
| Gain lock | software | the daemon's own lock. The UI does not offer to set it because of the dial, as on every device with one. While a lock set from a Deck key, the terminal mixer or the API is on, Mic setup and Options show its checkbox so you can release it; byte 15 is carried as read |
| Dial target | read | byte 12: 1 gain, 2 headphones, 3 monitor mix; named in the diagnostics dump, with where the reported gain came from |
| Mute ring colour, LED brightness | unmapped | wave3-research's bytes 10, 11, 13 and 15; carried as read where no setter owns them |
| Desktop volume controls | verified on hardware | the kernel's 'Mic Capture Volume', 'Mic Capture Switch' and 'PCM Playback Volume' kept in step with the block, as openwave does on the hardware; a change to the sink volume or the source mute in the desktop reached the block within a second. See below |
| Firmware version | read | bytes 21 to 23 of the device info block, openwave's offsets; shown in Options → Audio → INTERFACE and in the state's `device.firmware`. Two units read 1.2.2 and 1.2.4 there while bytes 6 to 8 read `00 03 07` on both, and bytes 0 and 1 read 5.3 and 5.4, LibreWave's two API versions. Not yet compared with the version Wave Link shows |
| Device info block (0x000A) | read | 64 bytes on two units, the length openwave requires before it drives a unit (wave3-research read 51); the diagnostics exporter masks the serial wherever it lands |

The microphone's ALSA card carries the three controls that a desktop's
sound settings and WirePlumber's restore at login act on. The kernel
caches those values and never reads them back from the device, so the
backend treats the config block as the one source of truth and keeps the
card in step with it, as openwave does. When the block changes (the dial,
the mute pad, a write from OpenXLR), the next poll writes the new value
to the card. The gain only goes from the block to the card.

The mute and the headphone level also go the other way. The backend
subscribes to the card's control events, and after something else
changes one of those two controls it reads the card on the next poll and
writes the change into the block. Its own writes to the card come back
as events too, so a change to a control it has just written waits for
the half-second readback; a turning dial would otherwise read the card
after every write. A read every 30 seconds catches a
change whose event was missed. If the subscription cannot be opened or
stops working, the backend reads the card every half second and tries
the subscription again every 30 seconds. A failed card read or
microphone write is retried after half a second. The diagnostics dump's
`alsa` line names the mode in use, `readback=events+30s` or
`readback=poll-500ms`.

wave3-research found its unit ignoring a gain written through the class
control. Firmware 1.2.4 does not: with OpenXLR stopped, a change to any
of the three controls, the gain included, shows in the block and in the
sound, so a desktop's gain change reaches the backend through the block
either way. A card gain that differs from the block is a stale cache.
The readback keeps the block in step on firmware that does not carry the
controls over by itself.

When the card shows up after USB connects, or the kernel replaces it
while USB stays connected, the backend looks for it again every two
seconds. It never takes a card that sits at another USB address than
the unit. Without its card the microphone is still driven, Options says
the desktop's controls are not kept in step, and the diagnostics dump
gives the reason on its `alsa` line.

WirePlumber writes the mute and volume it saved for the card's routes to
a card that appears, and when it starts. It saves them only when a
desktop application changes them through PipeWire, never after a change
made through ALSA, so after OpenXLR's changes its saved values are old
ones. The firmware takes them as the unit's settings (an owner's unit on
1.2.2 came back unmuted with the headphones at 100% after an audio
service restart). So the daemon keeps the unit's last settings on disk,
as it does for units without settings memory, and for five seconds after
each card arrival writes back the mute and headphone level it had: the
ones from before the card went away, else the last ones saved. On the
desk's unit, with OpenXLR at -27 dB and WirePlumber's saved -30 dB, the
headphones came back at -30 dB before this. A change made through
OpenXLR in those five seconds stays; one made on the unit or on the
desktop is undone. The last ones saved come from before a daemon start,
and a change made on the unit while the daemon was stopped looks the
same as the desktop's. When the unit stayed plugged in since the daemon
last opened it, in the same boot and at the same USB address, the daemon
writes them back only where they mute the microphone or turn the
headphones down. After a reboot or a replug it writes them back in full.

The one input strip is the capsule, not an XLR jack. The capabilities
say so with `xlrJacks` false, so the mixer names that strip Mic 1 rather
than XLR 1 and gives it the microphone icon, and the UI calls its
input the built-in microphone, never a jack. The Wave:3 has no XLR jack,
no phantom power, no second input, no output routing and no aux port, and
none of those is offered. None of the sources says whether the microphone keeps
its settings across a power cycle. The backend leaves `retainsSettings`
at true, so the daemon writes nothing on connect that the user did not
ask for, and a replug on real hardware decides it.

With another supported interface attached, the daemon drives that one:
the registry lists attached devices in its own order, the XLR interfaces
first and the three USB microphones last, and the daemon takes the first
when none has been picked. The interface picked from the header is kept
in `~/.config/openxlr/active-device.json` and driven again after a
restart, ahead of `OPENXLR_DEVICE`. The Wave:3 is driven when it is alone
among those on the bus or picked from the header, or through
`OPENXLR_DEVICE=0070` when nothing was picked.

The PipeWire node names in wave3-research's dump are
`alsa_input.usb-Elgato_Systems_Elgato_Wave_3_<serial>-00.mono-fallback`
and the matching `alsa_output`: udev turns the colon in the product
string into an underscore, and that is the fragment the daemon looks
for.

Kernel behaviour: the same full-duplex ordering bug as the XLR Dock and
the original Wave XLR, on some ports. An owner's unit (bcdDevice 1.22,
at full speed on a root port of an AMD xHCI controller) recorded
bit-exact zeros after some boots while every stream looked normal.
Opening capture before any playback made it work until the idle suspend
closed the capture. Restarting the daemon did not help; a replug did.
OpenXLR ships a WirePlumber rule
([packaging/53-openxlr-wave3-capture-hold.conf](../packaging/53-openxlr-wave3-capture-hold.conf))
that keeps the Wave:3's capture source always active, as openwave does.
The owner ran with the same settings over several reboots and the
silence did not come back. The rule matches the Wave:3's node names
and the Wave:3 MK.2's (see below), so the Wave:1 and the Wave XLR models
are not touched. The Debian, RPM and
Nix packages install it; a source install copies it by hand.

The maintainer's unit has not shown the bug. It runs at full speed
behind a hub and its kernel logs the XLR Dock's `bad transfer trb
length` warning, yet with playback running on its sink before capture
opened it recorded every time, in three trials. As on the dock, the port
and the controller seem to decide whether the bug shows.

The daemon opens capture first on every interface it drives. It links
the interface's capture into XLR 1 before it routes any mix into the interface's own sink: at startup,
including when `monitorOutput` in `daemon.json` or
`OPENXLR_MONITOR_OUTPUT` names the interface, when you pick the
interface as an output, and when the sweep rebuilds routes after a
replug or a profile switch. A unit that XLR 1 or XLR 2 is bound to gets
the same order: a route into its sink waits for the strip's capture. When
the interface's sink is there but its capture does not come within five
seconds, the route is made anyway and the journal says so. The capture-hold rules are still needed, since
applications that play straight to the interface open playback without
asking the daemon.

## Wave:1 (0fd9:006e)

The Wave:3's smaller sibling, a USB condenser microphone with a
headphone jack. Nobody on the project owns one and none of the three
sources above has probed one, so `Wave1Device` is the Wave:3 backend
under the Wave:1's product id and name. A published review of the
microphone (TechPowerUp's Wave:1 review) describes the settings, not
the wire: one dial that sets the headphone volume by default or the
gain when Wave Link is told so, the dial pressed to mute, and in Wave
Link the gain, headphone volume, mic/PC mix, ClipGuard, low cut and
gain lock. Those are the Wave:3's controls, and the two microphones
shipped on one software generation. The backend refuses a config block
of another length before it writes anything. Its input is the capsule,
so its strip is Mic 1, as on the Wave:3.

An owner's diagnostics archive, taken on 0.1.60 before any control was
touched, settled the reading side. The unit answered both blocks:
firmware 1.2.2 and a 16-byte config block holding gain 11 dB at 0,
mute off at 4, ClipGuard on at 5, headphone level 0 dB at 7, headphone
mute off at 9, mix 0 at 10 and the dial on headphones at 12, the
Wave:1's default according to the review. The kernel's card held Mic
Capture Volume 22 for those 11 dB, capture on and PCM Playback Volume
120, so the daemon had written the desktop volume mirror and it agreed
with the block. Bytes 2 and 3 read 0x00EC, as they do on both Wave:3
units checked since. The backend retransmits them as read.

The same owner's second archive, taken after every control in the UI
had been tried, covered the writes. The gain word held 5 dB where the
first archive had 11, with the dial still on headphones, so only
OpenXLR can have written it, and it was still there after the daemon
had restarted in between: the firmware takes a host write to the gain,
as firmware 1.2.4 on a Wave:3 does, where wave3-research says a Wave:3
ignores one. The owner saw the
microphone's LED turn red on Mute and the white LED follow the
headphone slider. ClipGuard and the mix were back at their defaults
when the archive was collected, so it shows nothing about them.

That archive also showed the desktop volume mirror lagging a gain
written from the UI: the card still held the first archive's 22 after
the block had moved to 5 dB. Since then the backend takes a gain word
it wrote and reads back with the dial elsewhere as the gain, reports
it and gives it to the card; a firmware that drops the write reads
back the dial's own word and nothing changes.

| Control | State | Notes |
|---|---|---|
| Gain 0 to 40 dB | verified on hardware | the Wave:3's word; an owner's block read 11 dB where the kernel's capture control read 22, two steps per dB as on the Wave:3, and a 5 dB set from the UI with the dial on headphones was in the block afterwards and survived a daemon restart |
| Mute | verified on hardware | byte 4; set from the UI, the owner saw the microphone's LED turn red. On the Wave:1 the dial is pressed to mute, and the press showing in the block is not confirmed yet |
| ClipGuard | read on hardware | byte 5, read as on; the setter awaits an archive collected with it changed |
| Headphone volume -60 to 0 dB | verified on hardware | the Wave:3's word, read as 0 dB with the kernel's playback control at 120; moved from the UI, the owner saw the white LED follow the slider |
| Direct monitor balance, as the crossfade | read on hardware | the Wave:3's word, read as 0, which on a Wave:3 is the computer alone; the review calls it the mic/PC mix; the setter and the direction on a Wave:1 await an archive collected with it changed |
| Headphone mute | read on hardware | byte 9, as on the Wave:3, read as unmuted on an owner's unit |
| Dial target | read on hardware | byte 12 read 2 (headphones) on an owner's unit, the review's default; the review gives the dial two targets, so 3 (monitor mix) should never appear. The target is set in Wave Link, not on the microphone, and OpenXLR does not write byte 12, so the gain word has not been read with the dial on gain on a Wave:1 |
| Low cut, gain lock | software | the submixer's and the daemon's, as on the Wave:3 |
| Desktop volume controls, firmware version | verified on hardware | the Wave:3's mirror and device info offsets; an owner's dump showed firmware 1.2.2 and the card's three controls in step with the block |

The daemon prefers the Wave:1 after everything else, the Wave:3 included:
it is driven when alone on the bus, picked from the header, or through
`OPENXLR_DEVICE=006e`. The node-name fragment is `Wave_1`.

What is left for an owner, with the steps under "Help confirm a
control" below: change ClipGuard and the mic/PC mix from the UI, leave
them changed, collect diagnostics, and say whether ClipGuard caught a
loud input and the mix changed what the headphones carry. The dump's
`config` line shows which bytes moved and `alsa` whether the card
followed. The gain word read with the dial on gain needs Wave Link to
switch the dial first, so it stays open until an owner who has done
that reports.

## Wave:3 MK.2 (0fd9:00ca)

A USB condenser microphone with a headphone jack, like the first Wave:3,
but built on the Wave FX platform of the Wave XLR MK.2 rather than on the
Wave:3's class-request dialect. Its USB descriptor has the MK.2 interface
layout: audio interfaces 0 to 2, the vendor interface 3 ("Elgato Wave:3
MK.2 Vendor") and a DFU interface 4. It enumerates at high speed, captures
two FLOAT_LE channels and plays three (FL FR FC, FLOAT_LE) or two
(S32_LE) at 48 or 96 kHz. `Wave3Mk2Device` is the Wave XLR MK.2's
backend with this model's id, name and controls. Its input is the
capsule, so its strip is Mic 1, as on the Wave:3.

The maintainer's unit (`bcdDevice 2.20`, build
`2025-12-02-14:53-ZP-Release`) answers the vendor block protocol at
`wIndex 0x0103` (and `0x0003`); `0x0203`, `0x0303` and `0x0403` stall.
Blocks `0x0000`, `0x0001`, `0x0002`, `0x0004`, `0x0005`, `0x0006`,
`0x0016` and `0x0017` answer, every read returning 256 bytes padded with
zeros. Block `0x0003` stalls, so there is no commit block, as on the
Dock MK.2. Block `0x0000` has the MK.2 identity layout: a hash at 12, the
serial at 35, the build string at 53, and bytes 5 to 7 reading `00 02
03`, firmware 0.2.3 in this model's numbering, which does not follow the
XLR MK.2's 1.0.x.

The maintainer moved each control on the microphone while a read-only
script logged every byte that changed:

| Block | Byte | Meaning |
|---|---|---|
| `0x0004` | 0 | gain in dB, 0 to 40; the kernel's 'Capture Volume' mirrors it |
| `0x0004` | 1, bit 0 | mute: the touch mute turned 0x62 into 0x63 |
| `0x0004` | 1, bits 0x02, 0x10, 0x20, 0x40, 0x80 | 0x02 the low cut (phantom power on the XLR MK.2), 0x20 the expander, 0x40 voice tune, 0x80 the compressor; 0x10, the XLR MK.2's low cut, does nothing here. The unit came with the low cut, expander and voice tune on (0x62) |
| `0x0004` | 2, bit 0, and 18 to 37 | the MK.2's EQ switch and four bands; the unit came with the Wave XLR MK.2's factory bands |
| `0x0004` | 10 | voice tune strength, as on the XLR MK.2; one of the dial's modes moves it (0 to 0x32 seen) |
| `0x0005` | 0 | headphone attenuation in quarter dB, 0 to 240 for 0 to -60 dB; the kernel's 'Playback Volume' reads 240 minus it |
| `0x0001` | 0 | crossfade, 0 to 200 with 100 the centre, but the other way from the XLR MK.2: 0 is the computer alone and 200 the microphone alone, so the backend mirrors it |
| `0x0016` | 60 | the dial's mode: 02 gain, 04 voice tune strength, 06 headphones, 08 crossfade |
| `0x0006` | 14 | flips between 0 and 1 with dial and mute activity; not identified |
| `0x0002` | | changes all the time; probably meters |

The processing switches came from a test on 2026-10-30 that flipped one
switch at a time and compared the microphone's own room noise before and
after, three alternating takes each. Monitoring was on another output and
the expander was held off to keep the noise floor steady. The low cut is
bit 0x02, which is phantom power on the XLR MK.2.

Then each control was written through `Wave3Mk2Device` and read back.
The unit's values were recorded first and put back at the end, and every
block read the same before and after.

| Control | State | Notes |
|---|---|---|
| Gain 0 to 40 dB | verified on hardware | 20, 40 and 34 written, read back from the block and from the kernel's capture control; the captured noise floor fell and rose with it; 45 is held to 40 |
| Mute | verified on hardware | the flag byte's bit 0; the kernel's capture switch turned off and the capture went silent, then came back on unmute |
| Headphone volume -60 to 0 dB | verified on hardware | -20, -60, -12.25 and -12 dB written; the kernel's playback control read 160, 0, 191 and 192. Not listened to |
| Crossfade | verified on hardware | 100, 0 and 200 written and read back (250 held to 200). The maintainer heard the direction reversed with the byte mapped straight, so the backend mirrors it |
| Microphone EQ on the unit | verified on hardware | measured with the microphone's own noise, see below. Band gain is written -12 to +12 dB only, not measured beyond; a band past that runs the EQ in software |
| Low cut | verified on hardware | bit 0x02, not the XLR MK.2's 0x10: clearing it raised 20 to 100 Hz of the room noise by 9 to 13 dB and left the rest flat |
| Compressor | verified on hardware | bit 0x80: setting it raised the noise floor by 5.5 dB, the compressor's make-up gain (median of three takes) |
| Voice tune and its strength | verified on hardware | bit 0x40 and byte 10: clearing the bit lowered the noise by 2.8 dB, and strength 16 to 100 raised it by 11.4 dB |
| Expander | mapped, not measured | bit 0x20, as on the XLR MK.2; steady room noise showed no clear change. The bit itself was seen set and cleared on firmware 1.0.1 |
| Compressor and expander settings on the unit | byte layout verified, not heard | block 0x0004, the expander at bytes 3 to 9 and the compressor at 11 to 17 ([layout](wave-xlr-pro-protocol.md#compressor-and-expander-on-the-unit)): each field seen written to both ends of its limits and read back on firmware 1.0.1. OpenXLR runs the microphone's compressor and expander there by default; how they sound from OpenXLR's writes is not yet checked by ear |
| ClipGuard | mapped, not measured | block byte 2, bit 0x04 set for off, as on the XLR MK.2 before its firmware 1.0.15; a limiter does not act on room noise |
| Phantom power, low impedance | not exposed | a USB microphone; the backend refuses both setters before any transfer and reports each as off |
| Gain lock | software | the daemon's, as on the Wave:3 |
| Firmware version | read on hardware | block `0x0000` bytes 5 to 7, 0.2.3; not compared with what Wave Link shows |
| Keeps its settings over a power cycle | assumed | as the Wave XLR MK.2 and the XLR Dock MK.2 do; not tested, so the daemon writes nothing at connect |

Nobody spoke for the EQ measurement. The signal was the capsule's
self-noise and the room at 34 dB gain, with one band on at a time and the
others off, written through the backend's whole-block write path. Each
spectrum is the median of 8192-point Hann frames, compared with
recordings taken with the switch off just before and after.

| Band | Result |
|---|---|
| Bell, +12 dB, 1 kHz, Q 1 | median of four alternating takes: +4.9 dB at 500 Hz, +8.8 at 707, +12.2 at 1 kHz, +7.6 at 1414, +3.1 at 2 kHz; the RBJ cookbook curve gives 4.0, 7.7, 12.0, 7.7 and 3.9 |
| Low pass, 1 kHz, Q 0.71 | 4, 8 and 16 kHz down about 24, 37 and 56 dB |
| High pass, 1 kHz, Q 0.71 | 250, 125 and 63 Hz down about 19, 31 and 39 dB |

So the unit runs the MK.2's EQ at the same offsets and with the same type
numbers. The backend drives it from firmware 0.2.3, the version it was
measured on; an older version leaves the EQ in software and says so.

Both capture channels carry the same signal, bit for bit: a second of
room noise read with `parec --channel-map=front-left,front-right` gave
identical samples on the left and the right. The strip takes the pair as
it takes the Wave:3's.

Kernel behaviour: the maintainer's unit has its own form of the ordering
bug, although it enumerates at high speed. When its playback opened
before its capture, three things were seen on 2026-10-30:

- After a daemon restart, with the microphone picked as the interface and
  the monitor output pointed at its headphones right after, the capture
  stalled. `/proc/asound/MK2/stream0` read `Capture: Status: Stop` next
  to `Playback: Status: Running`, and the source gave no data while
  PipeWire showed it running.
- With the capture held open by a WirePlumber rule, the playback stayed
  at `Status: Stop` instead and the sink sat at quantum 0 in `pw-top`.
  That test ran on a unit that was probably already stuck from the case
  above, so it does not show that the rule fails.
- After a replug, with the monitor output already on its headphones, both
  directions read `Running` and the capture delivered a steady buzz with
  no voice: energy only at multiples of 187.5 Hz, 48000 divided by 256.

A card profile cycle cleared the first case once and not again. What
cleared every case was to take the monitor output off the microphone so
its playback closed, reset the USB device (`libusb_reset_device` on
`0fd9:00ca`, allowed without root by the udev rule), let the capture
start, then point the monitor output back at the headphones. The buzz
came back about 15 minutes after one such recovery with nothing
restarted, and the same steps cleared it again.

Later the same day the pattern was plain: the microphone stalls whenever
the headphones play and stays clean while the monitor output is another
device. So the trouble is running both directions at once, not only the
order they start in. While stalled, the kernel ran the playback on USB
interface 2 altset 2 (S32_LE, two channels, explicit feedback) and the
capture on interface 1 altset 1 (FLOAT_LE). The unit also offers playback
in FLOAT_LE on three channels (FL FR FC, altset 1) and capture in S32_LE
(altset 2). PipeWire picks the two-channel S32_LE playback, in the Pro
Audio profile too. A likely reading is that the firmware expects the same
format both ways, float, which the Windows driver would open.

Two WirePlumber rules cover this unit.
`53-openxlr-wave3-capture-hold.conf` matches its capture node, so the
capture is the stream already running whenever anything opens the
headphones. `55-openxlr-wave3-mk2-playback.conf` asks PipeWire to open its
playback as FLOAT_LE on three channels; OpenXLR feeds FL and FR and leaves
the third channel unlinked. Whether the float playback ends the stall has
not been tried yet; with the rule in place,
`/proc/asound/MK2/pcm0p/sub0/hw_params` reads `FLOAT_LE` and `channels: 3`
while the headphones play.

Recordings of the buzz, made with the graph at quantum 256, show it does
not repeat bit for bit. The difference between two blocks of 256 samples
in a row sits about 28.5 dB below the signal. Measured over about a
second, 70 to 94 % of its energy sat within 3 Hz of multiples of 187.5 Hz,
the strongest at 187.5, 375, 562.5, 750 and 937.5 Hz, at -41 to -48 dBFS.
Room noise on the same unit put 2 to 4 % there. It also came while no mix
played into the headphones. A USB reset did not clear it once; removing
the link from the capture into the strip cleared it at once, so it looks
like a glitch in each graph cycle rather than a stalled stream.

The daemon routes a mix into the headphones once the kernel reports the
capture running, or after five seconds without it (30 seconds after a
USB reset). When the kernel keeps the capture stopped for 3 seconds while
the headphones play, it recovers the microphone the way that worked by
hand: mixes off the headphones, a USB reset, the mixes back once the
capture runs again. It does not look for the buzz. Recoveries are at
least two minutes apart; after three in 30 minutes the daemon stops
resetting and its journal asks for a replug. **Recover microphone** in
Options → Audio → INTERFACE removes the capture's links and makes them again
first, and resets the unit on USB only when the kernel still has the
capture stopped 2 seconds later. That the relink cures the buzz
rests on the one observation above. The capability is
`captureRecovery`, set for this model only.

The daemon prefers the Wave:3 MK.2 after every XLR interface and the
Wave:3, and before the Wave:1: it is driven when it is the only one of
those on the bus, when it is picked from the header (the pick is kept and
driven again after a restart), or through `OPENXLR_DEVICE=00ca` when
nothing was picked. The node-name fragment is
`Wave_3_MK.2`.

What is left for an owner: replug the microphone with nothing written on
connect and say whether the gain and headphone level come back as set;
listen to the headphone level; say whether the microphone still stalls
while its headphones play with rule 55 installed; and, with Wave Link on
Windows or macOS, capture the ClipGuard switch to confirm its offset,
and note the firmware version Wave Link shows.

## Wave Neo (0fd9:0098)

A USB microphone with a headphone jack and a touch mute, and no dial.
`WaveNeoDevice` is a backend of its own. Its input is the capsule, so its
strip is Mic 1, as on the Wave:3. The headphone jack plays the computer
only; the unit has no direct monitoring of the microphone.

The maintainer's unit (`bcdDevice 3.50`) is a UAC1 device at high speed.
Interface 0 is audio control, with a status interrupt endpoint (`0x87`),
1 the capture (mono, S24_3LE, 48 or 96 kHz), 2 the headphone playback
(stereo, the same formats), 3 HID (consumer and telephony keys; a tap of
the mute sends nothing there) and 4 DFU. There is no vendor interface.
snd-usb-audio binds interfaces 0 to 2 and usbhid binds 3. The microphone
path runs through an extension unit (9) that stalls every request, so the
kernel builds no control for the microphone's feature unit (7): ALSA shows
only 'PCM Playback Volume' and 'PCM Playback Switch', the headphones'
feature unit (8), -60 to 0 dB in 0.375 dB steps. There is no microphone
gain or mute in ALSA, and the desktop's volume for the Neo's input is
PipeWire's own.

USB captures of Wave Link on Windows show the memory requests of the
original Wave XLR's dialect (read `0x85`, write `0x05`, `wValue 0`) at
`wIndex 0x3300`, with a 19-byte block that Wave Link reads every 100 ms
and writes whole for every change. snd-usb-audio owns interface 0, and
Linux refuses a request addressed to an interface the caller has not
claimed, so OpenXLR sends them with the device as the recipient
(`bmRequestType 0xA0` to read, `0x20` to write), which usbfs passes on
without a claim. Nothing is detached and no interface is claimed.

| Byte | Meaning | Source |
|---|---|---|
| 0 and 1 | microphone gain, signed little-endian in 1/256 dB, 0 to `0x1E00` (0 to 30 dB). Wave Link writes whole dB | captures; the feature unit's own volume read back the same value at once after a block write on the desk |
| 4 | microphone mute, 0 or 1; the touch mute flips it. Muted capture is digital zero, and the mute survived a USB reset | captures and the desk |
| 7 and 8 | headphone level, signed little-endian in 1/256 dB, `0xC400` to 0 (-60 to 0 dB); the ALSA 'PCM Playback Volume' | captures and the desk |
| 9 | headphone mute, 0 or 1; the ALSA 'PCM Playback Switch' | captures |
| 16 and 17 | the mute light's brightness, 0 to 255, always written as an equal pair. Wave Link's 0 %, 17 %, 46 % and 100 % wrote `00`, `2B`, `76` and `FF` | captures and the desk |
| 2, 3, 5, 6, 10 to 15, 18 | zero in every capture and read; meaning unknown, written back as read | |

The unit raises a UAC1 status interrupt when a feature unit changes (`80
07` for the microphone, `80 08` for the headphones). The daemon reads the
block every 100 ms, as it polls every unit, and that is how a tap of the
touch mute reaches the UI; the interrupt endpoint is not read.

| Control | State | Notes |
|---|---|---|
| Reading the block through OpenXLR | measured on the unit | 2026-12-01, snd-usb-audio and usbhid attached: the backend opened the unit without claiming an interface and read `000f000000000060e800000000000000323200`, gain 15 dB, live, headphones at -23.625 dB, the light at 20 % |
| Gain 0 to 30 dB | verified | 2026-12-01: set from the UI on the desk, and the recorded level followed. Whole dB in bytes 0 and 1, every other byte as read |
| Mute | verified | 2026-12-01: set from the UI, and the recording followed. Byte 4 |
| The touch mute in the UI | verified | 2026-12-01: a tap showed in the UI. Read with the block every 100 ms |
| Headphone level, -60 to 0 dB | verified | 2026-12-01: a level 3 dB lower written through the backend read back as -26.625 dB, and the ALSA control (97 to 89) and the PipeWire sink's volume (-23.63 to -26.63 dB) followed at once; the original bytes were put back. A level is rounded to the unit's 0.375 dB step. OpenXLR's headphone slider and the desktop's volume for the Neo's headphones are one control. Heard on the desk through the daemon |
| Headphone mute | read only | byte 9, in the state as `hpMute`; set by the desktop's mute of the Neo's playback. A level written from OpenXLR leaves it as it is |
| Mute light brightness | verified | 2026-12-01: 100 % through the backend wrote `FF FF` and read back as 100 %, a second write of the same value sent nothing, and the unit's `32 32` went back afterwards. Checked by eye from the UI afterwards, 0 % off. Set from the **Light** slider in the hardware panel or `setLed` with `brightness` ([API](api.md#mute-light)) |
| Brightness after a replug | verified | 2026-12-01: after a replug the daemon logged its write and the light came back at the brightness set in OpenXLR. The daemon writes it at every connect because the unit read `32` when it came back from a virtual machine although it had been left at `00`; whether the unit keeps the value by itself was not isolated |

OpenXLR does not build Wave Link's Gain Lock, which stops other
applications changing the gain. No ALSA control reaches the Neo's gain, so
on Linux only OpenXLR changes it. The UI offers the daemon's own gain lock,
as it does on every unit without a gain dial.

The daemon ranks the Neo after every XLR interface and the other
microphones. It drives the Neo when it is the only supported unit on the
bus, when the user picks it from the header, or through
`OPENXLR_DEVICE=0098` when nothing is picked. The node-name fragment is
`Wave_Neo`.

On the desk the Neo's capture and headphones ran as the mixer's microphone
and monitor output on 2026-12-01.

<a name="other-microphones"></a>
## Other microphones and interfaces

OpenXLR does not need an Elgato device. Any source PipeWire lists for
capture works: a USB microphone, a headset, a webcam, another brand's
interface. It enters the mixer in one of two ways.

Bound to XLR 1 or XLR 2 ([manual](manual.md#input-bindings)), one mono
port of the source feeds both sides of the strip, which is then named
Mic 1 or Mic 2. The strip keeps its sends into every mix, its volume and
meter, the microphone EQ, its LV2, CLAP and VST3 insert chain and Mic
setup. XLR 1 also gets the software low cut and ClipGuard; ClipGuard needs
`swh-plugins`. The EQ and Mic setup run in the native plugin host, which
the packages include. Aux In and Line In cannot be bound.

As a capture input (Edit layout, **Add capture input**), the source gets a
channel of its own with sends, a volume, meters and its place in profiles,
fed from one mono port or a stereo pair. A capture
input hosts an insert chain of its own, shown in the UI's INPUTS card,
the racks and the matrix, and a mono capture input has Mic setup. It has
the microphone EQ too, always run on this computer, and the inserts on the
mixes it feeds process it too.

Everything after the inputs works the same with or without Elgato
hardware: application channels and routing, virtual microphones, monitor
mixes on any PipeWire output, mix inserts, the Flow window, desktop keys,
the terminal mixer, and the OpenDeck plugin's mixer, insert and output
actions.

A capture input's gain is the source's PipeWire volume
([manual](manual.md#capture-gain)). On a device with an ALSA capture
control PipeWire sets that control, so the gain is the device's own
preamp gain. On the maintainer's Logitech BRIO 4K Stream Edition the gain
OpenXLR shows matched 'Mic Capture Volume' in `amixer` at +54 and +36 dB,
and under its +18 dB floor the control stayed at +18 dB while PipeWire
attenuated the rest in software.

Beyond that volume and the source's mute, OpenXLR sends nothing to another
brand's device. Its phantom power, mute button, headphone level and onboard effects stay on the
device or with its own software. These need an Elgato device: every control in
the device sections above, the gain lock, recall on connect, last settings
restored on connect, the Wave XLR Pro's output routing, USB Aux mix,
zero-latency monitor path, Aux In and Line In, and the OpenDeck plugin's hardware
actions.

With no Elgato device attached, the daemon runs and builds the mixer as
usual. XLR 1 is shown and stays silent until it is bound: the header reads
"No interface." with a link to choose a microphone for it. XLR 2, Aux In
and Line In are hidden while no supported device has been attached since
the daemon started; XLR 2 can still be bound from Options, AUDIO, Input bindings, and
shows once it is. Profiles are saved under `generic` and hold the mixer
alone.

The routing, hotplug, restart and Sound Check cases for a bound source, and
a desk with no Elgato device, are covered by tests against a private
PipeWire server with simulated sources. The table below records which of
them have been checked with real hardware.

## Input bindings

XLR 1 and XLR 2 can take another capture source while the interface stays
driven ([manual](manual.md#input-bindings)). The private PipeWire suite
covers the routing, hotplug, restart and Sound Check cases with simulated
nodes. On real units, so far:

| Check | State | Notes |
|---|---|---|
| A Wave:3's controls while it is driven as an additional interface beside a Wave XLR Pro | verified on hardware | the controls a strip bound to that Wave:3 shows. Gain, mute, ClipGuard, headphone level and the crossfade, written through `setWaveControl` and read back in the block; writes to the Pro leave the Wave:3 alone and the other way round. Not yet checked on a bound strip |
| A Wave:3 recording with its sink already playing | verified on hardware | on the maintainer's port, playback first and then capture still recorded, so a strip bound to this unit does not depend on the capture-hold rule there. An owner's unit on another port needed the rule |
| XLR 1 bound to another microphone with a Wave XLR Pro primary: audio on XLR 1, XLR 2 and Aux In, the keep-the-microphone capture channel | not yet checked | |
| The Pro's gain, mute, phantom, low cut, ClipGuard, voice tune and dial on the capture channel that carries its input, headphone and output controls unchanged | not yet checked | |
| The Pro's zero-latency monitor path following the carrying channel, off with a second monitor output | not yet checked | |
| The Pro's zero-latency monitor path off while XLR 1 runs a software effect, the jacks hearing the effect | not yet checked | |
| XLR 2's zero-latency path on the Pro's jacks | verified on hardware | 2026-10-31, monitor on Headphones 1, XLR 2's Monitor send unmuted: the path opened at 0 dB and XLR 2 reached the jacks' mix once, at a flat -21 dB against its capture with coherence 1.000; the send at 0.5 set -18 dB and measured 18 dB down; the voice changer on XLR 2 closed the path and the jacks then carried the changed voice through the send (coherence 0.009 against the dry capture); muting the send closed it. Not heard by ear |
| Software low cut, ClipGuard, inserts and Mic setup on a bound XLR 1 | not yet checked | |
| The crossfade's line naming where the interface's own microphone plays | not yet checked | |
| XLR 2 on another source while XLR 1 is bound; both strips on one port | not yet checked | |
| Unplugging and replugging the bound source, and the primary interface while a strip is bound | not yet checked | |
| Bindings and the capture channel after a daemon restart; no interface attached, binding from the header and `generic` profiles | not yet checked | |
| A Wave:3 primary with XLR 1 on another microphone: its controls in the UI, the crossfade line | not yet checked | |
| An XLR Dock primary with XLR 1 bound elsewhere: dock controls, live capture on return to the jack | not yet checked | |
| A Bluetooth headset bound to XLR 1: the headset profile switch and back | not yet checked | |
| Stream Deck keys and the Omarchy bar naming the channel that carries the interface's microphone | not yet checked | |
| A capture input's own insert chain and Mic setup on a mono capture input, in the UI and the terminal mixer | not yet checked | |
| The unit controls following a capture input bound to an additional interface's input | not yet checked | |
| Changing a capture input's source in place: the channel keeps its id, sends and inserts, the old source is released | not yet checked | |

<a name="mic-setup"></a>
## Mic setup

[Mic setup](manual.md#mic-setup) runs on any microphone the mixer carries.
The private PipeWire suite covers the meter before the chain, the take's
waveform, Raw and Processed on XLR and capture inputs, and Hear myself
opening a muted send, with simulated nodes. On real units, so far:

| Check | State | Notes |
|---|---|---|
| Hear myself on a Wave XLR Pro: the zero-latency path off for the session, the voice with its effects in the headphones, the latency the window says against what is heard | not yet checked | |
| Raw and Processed by ear, on a looped take and on the live microphone: no click or gap at the switch | not yet checked | |
| The meter before the chain against the unit's gain, and the clipping warning at full scale | not yet checked | |
| Suggest gain on a Pro, an XLR Dock, a Wave:3 and an additional interface: the accepted gain puts speech in the band, and the gain lock holds it back | not yet checked | |
| A looped take by ear where it starts over: no click | not yet checked | |
| The gain beside the meter on a Pro, an XLR Dock, a Wave:3 and an additional interface | not yet checked | |
| A starting preset and its undo heard at once on a looped take, with the EQ on the unit outside the session | not yet checked | |
| Edits on the embedded EQ graph heard live while the take loops | not yet checked | |
| An insert's bypass and its editor opened from Shape | not yet checked | |
| Phantom power from Position on a condenser, with the settling note on a Pro | not yet checked | |
| Measure room noise in a real room: the 4 dB margin and the rule that asks again after talk, the expander's own meter with RNNoise and DeepFilterNet on, and the compressor's make-up gain taken out on a Wave:3 MK.2, an XLR Dock MK.2 and a Pro | not yet checked | |
| The Position tips for a Wave:3's capsule: the side to speak into | not yet checked | |

## Every device gets

- Capability-driven UI: controls, channels, and mixes the device does
  not have are not shown
- Per-device profiles: named scenes of hardware state plus the whole
  submix, recalled from the UI, the API or a Stream Deck key, and one
  of them on connect if chosen
- Last settings restored on connect for Wave XLR and the first XLR Dock,
  plus a reset to the defaults recorded after a power cycle. A restore
  that fails partway is tried again, up to three attempts, and a daemon
  start keeps a mute and a lower headphone level set on a unit that stayed
  plugged in. The Pro and the MK.2 family, the XLR
  Dock MK.2 included, keep their settings on board (verified by
  replugging the dock); the Wave:3, Wave:3 MK.2 and Wave:1 are assumed to until a
  replug with nothing written on connect decides it (checklist step 8)
- Multi-device switching: a header picker chooses which interface
  OpenXLR drives, and the pick is driven again after a restart even when
  another interface enumerates first; the mixer's input channels follow it
- More than one unit at once, two of one model included: up to four
  additional interfaces next to the primary. Run on hardware with a
  Wave XLR Pro primary beside an XLR Dock and beside a Wave:3; two of one
  model only with simulated units so far;
  [wave-interfaces.md](wave-interfaces.md#what-still-needs-hardware)
  lists what an owner of two units checks
- On switch, the hardware channels' monitor sends come up muted, so the
  newly patched mic does not reach the speakers until unmuted
- Undo and redo of the unit's own controls from any client, where the
  unit has them: gain, low cut, ClipGuard, expander, compressor, voice
  tune, headphone levels, the crossfade, low impedance, the USB Aux level
  and the Line In gain. A step never writes phantom power, the mute or a
  lock, leaves a locked gain or level where it is, and goes only to the
  unit it was made on. Checked on the desk's units, the Wave XLR Pro's
  phantom power, level locks and gain lock included
  ([manual](manual.md#undo-and-redo))
- OpenDeck plugin: every switch, mute, and level on a Stream Deck, with
  live state

## Help confirm a control

Anything marked "coded" above can be
confirmed in a few minutes:

1. Install OpenXLR per the [README](../README.md), including the udev
   rule.
2. Toggle the control and check the effect on the device itself: an
   LED, the sound in the headphones, a condenser mic on the XLR.
3. In the app: Options, then SUPPORT, then Collect diagnostics.
4. Open an [issue](https://github.com/emaspa/openxlr/issues) with the
   archive and what you observed.

MK.1 owners can help confirm ClipGuard and the mic/PC crossfade, and map
the low cut and the hardware-save action with an ordered Wave Link
capture. The
[USB capture guide](usb-capture.md) explains the process in about 15
minutes, no programming needed.

A Wave:3 owner confirms the controls still open with the following, in
the order that risks least, each result with the diagnostics archive:

1. Plug the microphone in with the udev rule installed. Alone on the
   bus the daemon drives it at once; next to another supported
   interface it drives that one and lists the Wave:3 in the header
   picker, so pick it. The diagnostics dump shows a 16-byte `config`
   block, a `dial` line and a `gain` line. If the block is another
   length, stop there and report it.
2. Turn the dial through its three modes and take a dump in each: the
   `dial` line follows (gain, headphones, monitor mix), and the first
   two bytes of the block either stay at the gain or follow the dial's
   value in headphone and mix mode. That decides which reading of those
   bytes is right and whether the backend's gain handling can be
   simplified.
3. Mute from the UI and from the capacitive pad: the state and the
   LED ring agree both ways.
4. ClipGuard from the UI: the setting survives a readback, and a
   loud signal is caught by the hardware. If the byte does nothing, say
   so; the software limiter can take over.
5. Headphone volume from the UI: the level in the headphones
   follows, -60 dB is near silence, 0 dB is the loudest. Then turn the
   dial in headphone mode down to its floor and take a dump: `hpMute`
   in the state turns on if the firmware asserts it there. Raise the
   volume from the UI: sound is back and `hpMute` is off.
6. Gain from the UI with the dial on gain: the microphone's own
   gain display and the recorded level follow. Firmware 1.2.4 took the
   write on the maintainer's unit; say if yours snaps back, which is what
   wave3-research saw on an older firmware.
7. The crossfade from the UI, settled by ear on the maintainer's
   unit: with a playback stream running and the microphone live, the left
   end leaves only the microphone in the headphones and the right end
   only the computer. Say if yours differs.
8. Clear the "On connect" profile picker under the profile list, so
   nothing is written on connect, then unplug and replug: the settings
   from before are still there, or the microphone came back at
   defaults, which decides `retainsSettings`.
9. Reboot with the capture-hold rule installed, play through the
   microphone's own sink before anything records from it, then record:
   sound every time. One owner confirmed this over several reboots; say
   whether your unit records silence without the rule, and which USB port
   and controller it is on.
10. Change the microphone's output volume and mute its input in the
    desktop's sound settings: within a second the headphones and the
    mute ring follow, and so does the UI. Then turn the dial in
    headphone mode: the desktop's slider follows.
11. Options → Audio → INTERFACE shows a firmware version. Say whether it
    matches the one Wave Link shows for the microphone.

An owner of two supported units confirms driving them together with the
following, each result with the diagnostics archive:

1. Plug both in. The header picker lists both, two of one model with
   their USB ports. Note each unit's `id` in the state's
   `waveInterfaces`, unplug one, plug it into another port: a unit with
   a serial keeps its id.
2. Pick each in turn as the primary: the first input strip (XLR 1, or
   Mic 1 on a Wave:3, Wave:3 MK.2, Wave:1 or Wave Neo) carries that unit's
   microphone, never the other's, and the daemon log names no fallback
   to the model name. If it does, include the `pactl list short sources`
   output; it shows how udev spelled the serial.
3. Enable the other unit under Options → Audio → Additional
   interfaces. Its gain, mute and phantom power move that unit only, and
   the primary's controls move the primary only.
4. Add its microphone with Add input channel in the Additional
   interfaces window: the new channel carries that unit's microphone. On a Pro, microphone 2 carries the second
   input.
5. With two XLR Docks, collect diagnostics with each dock as the
   primary in turn: the `paths` line names a different ALSA card each
   time, and gain, mute and headphone volume on one dock leave the
   other's alone.
6. With a Wave XLR Pro among them, its card is in the pro-audio profile
   whether it is primary or additional, the other card's profile is
   unchanged, and Headphones 1, Headphones 2 and Line Out switch that
   Pro's outputs.
