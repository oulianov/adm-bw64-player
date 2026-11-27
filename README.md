# ADM BW64 Player

A desktop player for ADM BW64 files: Dolby Atmos masters and other object-based WAVE files. The mix is rendered
while it plays, for whatever the computer is currently playing through:

- headphones get a binaural render,
- a 5.1 soundbar gets 5.1, a 7.1.4 receiver gets 7.1.4, and so on,
- anything else, or a device the system knows nothing about, gets stereo.

The render follows the output device: plug in headphones mid-song and it switches to binaural.

It is a thin shell around two projects, both included as submodules:

- [Cavern](https://github.com/oulianov/Cavern) reads the file with its object metadata and does the rendering.
- [mpv-cavern](https://github.com/oulianov/mpv-cavern), a fork of mpv, plays the result and owns the timeline and
  the audio device.

## What it does

- Opens `.wav`, `.bw64` and `.bwf` files, by button, drag and drop, or as a command line argument.
- Play, pause, seek, volume.
- Picks the layout from the output device, or lets you force one: Binaural, Stereo, 5.1, 7.1, 5.1.2, 5.1.4, 7.1.4.
- **Before and after.** Add the mix the file was made from (an mp3, a FLAC...) and a switch plays it in place
  of the render, at the same position and without a gap.
- **Waveforms.** Two scrolling panels show the channels feeding the output (the file's own, or the original's
  left and right) and the channels sent to the device.
- **Solo and mute.** In the source panel:
  - click a channel to play it alone, click it again to play everything,
  - Shift-click to add a channel to the ones playing, or take it out,
  - Command-click or Control-click to mute a channel, or stop muting it.

## Getting it

The submodules are required, so clone with them:

```sh
git clone --recurse-submodules git@github.com:oulianov/adm-bw64-player.git
cd adm-bw64-player
```

In an existing clone, `git submodule update --init` fetches them.

## Requirements

- The .NET 8 SDK, or a newer SDK with the .NET 8 runtime installed.
- To build the audio engine: meson, ninja, a C compiler, and the libraries mpv depends on (FFmpeg, libass,
  libplacebo...). On macOS, `brew install mpv meson` brings all of that in, and the Xcode command line tools
  provide the Swift compiler mpv needs.

## Build and run

```sh
scripts/build-mpv.sh                                  # builds mpv-cavern into build/mpv/mpv, once
dotnet run --project src/AdmBw64Player                # opens the player
dotnet run --project src/AdmBw64Player -- mix.wav     # opens it playing a file
dotnet run --project src/AdmBw64Player -- mix.wav original.mp3    # with the original to compare it with
```

The player looks for the mpv binary in the `ADMBW64_MPV` environment variable, next to its own executable,
then in `build/mpv`. It needs this fork: a stock mpv does not have the decoder the player talks to.

## Tests

```sh
dotnet test tests/AdmBw64Player.Tests
```

The tests write a small ADM file with Cavern and render it. Those that play it through the real mpv binary
report as inconclusive until `scripts/build-mpv.sh` has been run.

## How it works

```
ADM BW64 file ──► mpv-cavern (demuxer, timeline, seeking, audio output)
                     │  ad_cavernpipe decoder: "render samples 96000..97024"
                     ▼  Unix socket (named pipe on Windows)
                  AdmBw64Player
                     Cavern reads the file with its object metadata
                     and renders that range to the current layout
                     │  float PCM in that layout
                     ▼
                  mpv-cavern ──► audio device
```

- **mpv-cavern** runs without a window as the audio engine. Its CavernPipe decoder handles the audio track.
  mpv's own WAVE demuxer drops the chunks that carry the object metadata, so for PCM sources the decoder does
  not send audio: it names the sample ranges mpv is about to play, and gets them back rendered. The wire format
  is described at the top of `mpv-cavern/audio/decode/ad_cavernpipe.c` and in the fork's README.
- **`src/AdmBw64Player.Core`** is the other end of that connection (`RenderPipeServer`), the Cavern render
  (`AdmRenderer`), the detection of the output device (`OutputDevice`), and the mpv process (`MpvPlayer`).
  `Player` ties them together.
- **`src/AdmBw64Player`** is the window, built with Avalonia.

When the layout changes, the server hangs up on the decoder. The decoder reconnects, learns the new layout,
asks for the same range again, and mpv reopens the device if the channel count changed.

The original mix is decoded once, by the same mpv binary, to stereo at the file's sample rate. While it is
selected, the server answers mpv's requests with it on the front left and right channels of the current layout,
so nothing about the stream changes and the switch is seamless.

Solo and mute use the mute switch Cavern has on every source. No audio processing is added on top of Cavern:
binaural is Cavern's headphone virtualizer followed by its limiter, set up the way Cavern's own Cavernize does.

## Limits

- Detection of the output device is implemented for macOS only. Elsewhere the layout is stereo until one is
  picked by hand, and only the macOS build of the decoder has been run.
- The loudspeaker layout of a device is the one configured for it in Audio MIDI Setup, read the same way mpv
  reads it, so the render reaches the device without another downmix.
- Headphones are recognized by the headphone jack, by name, or by being a two-channel Bluetooth device.
  A Bluetooth speaker with an unhelpful name needs the layout set to Stereo by hand.
- Binaural needs a 48 kHz file, the rate of Cavern's built-in HRIR set. Other rates are rendered in stereo.
- Binaural comes out louder than the loudspeaker renders, and on loud passages Cavern's limiter turns the gain
  down in audible steps.
- Levels are left as they are when comparing: a stereo master is usually several dB louder than a loudspeaker
  render of its Atmos mix.
- Changes made while playing (layout, before and after, solo, mute) are heard after about a quarter to half a
  second, the audio mpv has already buffered.
- If the player is killed outright, the mpv process it started keeps running and has to be stopped by hand.

## Licences

Cavern and mpv keep their own licences, found in `Cavern/LICENSE.md` and in `mpv-cavern/Copyright`. Read
Cavern's before any public or commercial use.
