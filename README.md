# ADM BW64 Player

A desktop player for ADM BW64 files: Dolby Atmos masters and other object-based WAVE files. The mix is rendered
while it plays, for whatever the computer is currently playing through:

- headphones get a binaural render,
- a 5.1 soundbar gets 5.1, a 7.1.4 receiver gets 7.1.4, and so on,
- anything else, or a device the system knows nothing about, gets stereo.

The render follows the output device: plug in headphones mid-song and it switches to binaural.

It renders the way the [EAR Production Suite](https://ear-production-suite.ebu.io/) does: loudspeakers with the
EBU ADM Renderer (Recommendation ITU-R BS.2127), headphones with the BEAR, the Binaural EBU ADM Renderer
(EBU Tech 3396). Both are ported to C# in `src/AdmBw64Player.Core/Ear`. Around them:

- [mpv-cavern](https://github.com/oulianov/mpv-cavern), a fork of mpv, plays the result and owns the timeline and
  the audio device.
- [Cavern](https://github.com/oulianov/Cavern) reads the audio samples of the file.
- [ear-production-suite](https://github.com/ebu/ear-production-suite) is there as the reference the port was made
  from. Nothing is built from it.

## What it does

- Opens `.wav`, `.bw64` and `.bwf` files, by button, drag and drop, or as a command line argument.
- Play, pause, seek, volume.
- Picks the layout from the output device, or lets you force one: Binaural, Stereo, 5.1, 7.1, 5.1.2, 5.1.4, 7.1.4.
- Renders objects, bed channels and ambisonics (HOA), from polar or Cartesian metadata. A Dolby Atmos master's bed
  is recognised and treated as the standard 7.1.2, 7.1 or 5.1 it is.
- **Head tracking.** With the box ticked, the binaural render turns with a head tracker that sends its orientation
  over OSC to UDP port 8000, in any of the forms the EAR Production Suite accepts (`/ypr`, `/quaternion`,
  `/rotation`, `/SceneRotator/quaternions` and others).
- **Binaural render.** Headphones are rendered with the BEAR. Two more, experimental modes appear in the list only
  when their filters exist on the machine, as `dodo.json` or `apap.json` (with its WAVE files) in a
  `local/filters` folder; that folder is never part of this repository.
- **Before and after.** Add the mix the file was made from (an mp3, a FLAC...) and a switch plays it in place
  of the render, at the same position and without a gap.
- **Waveforms.** Two scrolling panels show the channels feeding the output (the file's own, or the original's
  left and right) and the channels sent to the device.
- **Solo and mute.** In the source panel:
  - click a channel to play it alone, click it again to play everything,
  - Shift-click to add a channel to the ones playing, or take it out,
  - Command-click or Control-click to mute a channel, or stop muting it.

## Getting it

Two submodules are required, `Cavern` and `mpv-cavern`:

```sh
git clone git@github.com:oulianov/adm-bw64-player.git
cd adm-bw64-player
git submodule update --init Cavern mpv-cavern
```

`ear-production-suite` is only needed to read the code the renderers were ported from.

## Requirements

- The .NET 8 SDK, or a newer SDK with the .NET 8 runtime installed.
- To build the audio engine: meson, ninja, a C compiler, and the libraries mpv depends on (FFmpeg, libass,
  libplacebo...). On macOS, `brew install mpv meson` brings all of that in, and the Xcode command line tools
  provide the Swift compiler mpv needs.

## Build and run

```sh
scripts/build-mpv.sh                                  # builds mpv-cavern into build/mpv/mpv, once
scripts/fetch-bear-data.sh                            # downloads the binaural impulse responses into build/bear, once
dotnet run --project src/AdmBw64Player                # opens the player
dotnet run --project src/AdmBw64Player -- mix.wav     # opens it playing a file
dotnet run --project src/AdmBw64Player -- mix.wav original.mp3    # with the original to compare it with
```

The player looks for the mpv binary in the `ADMBW64_MPV` environment variable, next to its own executable,
then in `build/mpv`. It needs this fork: a stock mpv does not have the decoder the player talks to.

The binaural render needs the BEAR's data file, 1.3 MB of impulse responses of a dummy head in a room, published
with the [BEAR](https://github.com/ebu/bear/releases). The player looks for it in the `ADMBW64_BEAR_DATA`
environment variable, in a `bear` folder next to its executable, then in `build/bear`. Without it headphones get
stereo. `scripts/fetch-bear-data.sh full` downloads the 235 MB set instead, measured for 180 head orientations:
with it the room stays in place when the head turns, with the small one the room turns with the head.

## Tests

```sh
dotnet test tests/AdmBw64Player.Tests
```

The gain calculations and the metadata reader are compared with values from the EBU's reference renderer
(the `ear` Python package), stored with the tests. Tests that play through the real mpv binary, or that need the
BEAR's data file, report as inconclusive until `scripts/build-mpv.sh` and `scripts/fetch-bear-data.sh` have been run.

## Tools

Two small programs check a render without anyone listening, and a third writes the filters of the Dodo and Apap
modes into `local/filters` (plain JSON and 32-bit float WAVE) from the original files they come from:

```sh
dotnet run --project tools/RenderProbe -c Release -- mix.wav          # band energies, peak, clipped samples and speed per render
dotnet run --project tools/UiProbe -c Release -- mix.wav pictures     # plays through every layout at volume 0, saves the window
dotnet run --project tools/FilterExport -c Release                    # local/dodo/tables and local/apap to local/filters
```

## The Blood player

`blood` has a second player, written in [Blood](https://github.com/anomalyco/blood). It is one program for macOS,
Windows and Linux, and a web page. Its renderers are ports of the ones in `src/AdmBw64Player.Core`: they put
out the same samples, in the program and in the browser. The Dodo mode alone differs by rounding, 130 dB below the sound.

- **Move sources while they play.** Drag one in the room, with Shift for its height, or use the sliders for its
  place, gain, size and diffuseness. A source can keep the movement the file gives it, or stand still.
- **See the sound.** Each object is a drop of blood that swells with its level, over a pool that mirrors it; bed channels
  are bone. Nothing moves unless the sound or you move it.
- **Metadata.** Every element of the file's ADM metadata, with its XML.
- **Export** to ADM BW64 with your changes in the metadata and the audio as it is, or a render as WAVE (24-bit or
  float) or FLAC: Binaural, Stereo, 5.1, 7.1, 5.1.2, 5.1.4, 7.1.2, 7.1.4, 9.1.4, 9.1.6 or 22.2.
- **Three binaural renders**, BEAR, Dodo and Apap, to switch between while it plays and to export.
- Solo, mute, and a slider that turns your head in the binaural render.
- It opens with a piece of its own, made while it plays (`blood/demo`).

It needs Blood in the version `blood/workspace.blood` names, and the `blood/vendor/blood-media` submodule:

```sh
git submodule update --init blood/vendor/blood-media
scripts/fetch-bear-data.sh
(cd blood && blood pkg fetch)               # Blood's own packages, once
blood/tools/build-desktop.sh packages      # the program, packed for this system
blood/tools/build-site.sh site             # the web page: serve the folder and open it
```

The program takes a file as its argument. On Linux it asks for files with `zenity`.

The Dodo and Apap modes need the filters in `local/filters`, which are never part of a package or of the published page.
Without them only the BEAR is offered. The program looks for the folder in the `ADM_PLAYER_FILTERS` environment variable,
then in the checkout it is in. A page served from this machine has them when its folder has a link to them:

```sh
ln -s "$PWD/local/filters" site/filters
```

| Folder | |
|---|---|
| `blood/engine` | metadata, renderers, playback of a file, export |
| `blood/player` | the interface, shared by the program and the page |
| `blood/desktop` | the program: window, picture of the room, sound device (Core Audio, WASAPI, ALSA), files |
| `blood/web`, `blood/web_engine`, `blood/web_ui` | the page: the engine runs in a worker, the interface and the WebGL room on the page |
| `blood/demo` | the piece it opens with |
| `blood/cli` | renders files without playing them |

```sh
cd blood
export ADM_PLAYER_DATA=...      # a folder with the three data files, such as the data folder of the page
blood test engine
blood test desktop
tools/same-sound.sh             # the demo's samples are the same as on every other system
```

`.github/workflows/blood-release.yml` builds, tests and packs the program on each system, and makes a release of a
tag such as `v1.0.0`. `.github/workflows/blood-page.yml` puts the page on GitHub Pages.

Only the macOS program has been run. A device with fewer channels than the chosen layout gets it mixed down to two.
Head tracking over OSC and the comparison with an original are in the C# player only.

## How it works

```
ADM BW64 file ──► mpv-cavern (demuxer, timeline, seeking, audio output)
                     │  ad_cavernpipe decoder: "render samples 96000..97024"
                     ▼  Unix socket (named pipe on Windows)
                  AdmBw64Player
                     reads the file's ADM metadata and its samples,
                     renders that range to the current layout
                     │  float PCM in that layout
                     ▼
                  mpv-cavern ──► audio device
```

- **mpv-cavern** runs without a window as the audio engine. Its CavernPipe decoder handles the audio track.
  mpv's own WAVE demuxer drops the chunks that carry the object metadata, so for PCM sources the decoder does
  not send audio: it names the sample ranges mpv is about to play, and gets them back rendered. The wire format
  is described at the top of `mpv-cavern/audio/decode/ad_cavernpipe.c` and in the fork's README.
- **`src/AdmBw64Player.Core`** is the other end of that connection (`RenderPipeServer`), the detection of the
  output device (`OutputDevice`), the mpv process (`MpvPlayer`) and the head tracker input (`HeadTracker`).
  `AdmRenderer` reads the file and drives a renderer; `Player` ties everything together.
- **`src/AdmBw64Player.Core/Ear`** is the rendering, ported from the EAR Production Suite's sources:
  - `Adm` reads the `axml` and `chna` chunks and selects what to render, as the reference renderer does.
  - `Gains` is libear: the panner over a loudspeaker layout, object size, bed channels and their downmix rules,
    the ambisonics decoder, the decorrelation filters.
  - `Render` has the two renderers. `LoudspeakerRenderer` is the suite's monitoring processor. `BearRenderer` is
    the BEAR: sounds are panned over 24 virtual loudspeakers, each sound is delayed for each ear, and each
    loudspeaker is filtered with its two room impulse responses from the data file.
  - `Dsp` has what they share: FFT filtering, fractional delays.
- **`src/AdmBw64Player`** is the window, built with Avalonia.

When the layout changes, the server hangs up on the decoder. The decoder reconnects, learns the new layout,
asks for the same range again, and mpv reopens the device if the channel count changed.

The original mix is decoded once, by the same mpv binary, to stereo at the file's sample rate. While it is
selected, the server answers mpv's requests with it on the front left and right channels of the current layout,
so nothing about the stream changes and the switch is seamless.

No processing is added to what the EAR Production Suite does: no limiter, no loudness matching, no equaliser.

## Limits

- Detection of the output device is implemented for macOS only. Elsewhere the layout is stereo until one is
  picked by hand, and only the macOS build of the decoder has been run.
- The loudspeaker layout of a device is the one configured for it in Audio MIDI Setup, read the same way mpv
  reads it, so the render reaches the device without another downmix.
- Headphones are recognized by the headphone jack, by name, or by being a two-channel Bluetooth device.
  A Bluetooth speaker with an unhelpful name needs the layout set to Stereo by hand.
- Binaural needs a 48 kHz file, the rate of the BEAR's impulse responses. Other rates are rendered in stereo.
- The binaural render is thin below 50 Hz: the BEAR's impulse responses were measured through loudspeakers and
  fall off there. From 60 Hz up it is in balance with the loudspeaker renders.
- There is no limiter, as in the EAR Production Suite. A loud master can exceed full scale in binaural by a
  fraction of a dB on a few samples; turn the volume down a notch if that matters.
- The LFE channel is played on the subwoofer of layouts that have one and dropped otherwise, binaural included.
  That is what the EBU renderers do.
- Not rendered, because libear does not: channel lock, divergence, zone exclusion, screen-related metadata.
- An output device whose loudspeakers are not one of the supported layouts gets the largest supported layout
  it contains; its other loudspeakers stay silent.
- Levels are left as they are when comparing: a stereo master is usually several dB louder than a loudspeaker
  render of its Atmos mix.
- Changes made while playing (layout, before and after, solo, mute) are heard after about a quarter to half a
  second, the audio mpv has already buffered.
- If the player is killed outright, the mpv process it started keeps running and has to be stopped by hand.

## Licences

Cavern and mpv keep their own licences, found in `Cavern/LICENSE.md` and in `mpv-cavern/Copyright`. Read
Cavern's before any public or commercial use.

The code in `src/AdmBw64Player.Core/Ear` is a port of [libear](https://github.com/ebu/libear),
[BEAR](https://github.com/ebu/bear) and parts of the
[EAR Production Suite](https://github.com/ebu/ear-production-suite); each file names what it ports. libear and
BEAR are under the Apache License 2.0, the EAR Production Suite under the GPL v3: check
`ear-production-suite/LICENSE.TXT` before distributing. `Ear/Resources` holds the ITU-R BS.2094 common
definitions and a spherical design by Gräf and Potts, both as shipped with the EBU's renderers. The BEAR's data
file is downloaded, not included.
