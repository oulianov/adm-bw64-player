<div align="center">

# ADM BW64 Player

**Play a Dolby Atmos master and move every sound in it while it plays.**

[Open it in the browser](https://oulianov.github.io/adm-bw64-player/) | [Get started](#get-started) | [Benchmark](#benchmark) | [Command line](#command-line)

https://github.com/user-attachments/assets/36e1b787-23ac-4fbe-ad64-a9d69ffda9a7

The demo in its binaural render. Put on headphones and turn the sound on.

</div>

> [!WARNING]
> Experimental

ADM BW64 Player renders object-based audio to headphones or loudspeakers in real time. It runs natively on macOS, Linux and Windows, and in the browser as WebAssembly. It is written in [Blood](https://github.com/anomalyco/blood).

- **Movable sources.** Drag a source in the room, or set its position, gain, size and diffuseness. It can keep the movement stored in the file or stand still.
- **EBU renderers.** Loudspeakers follow Recommendation ITU-R BS.2127. Headphones use the BEAR (EBU Tech 3396), which turns with your head. Both are ports of the [EAR Production Suite](https://github.com/ebu/ear-production-suite), with no limiter, equaliser or loudness matching added.
- **Same samples everywhere.** Every build renders the demo on macOS, Linux x86-64, Linux arm64 and Windows, and fails if one sample differs.
- **Metadata inspector.** It shows every element of the file's ADM metadata with its XML.
- **Export.** Write an ADM BW64 file with your changes in its metadata and its audio untouched, or a render as 24-bit WAVE, float WAVE or FLAC.
- **11 outputs.** Binaural, stereo, 5.1, 7.1, 5.1.2, 5.1.4, 7.1.2, 7.1.4, 9.1.4, 9.1.6 and 22.2.

## Benchmark

<img src="docs/bench.svg" alt="Render speed: Blood 58× real time, C# 44× real time. Time to decode: Blood 88 ms, C# 275 ms." width="760">

Binaural render of the 80-second, 16-channel demo on an Apple M3 Pro. Each figure is the median of 9 runs. C# is the [previous player](legacy/README.md), which runs the same algorithm and puts out the same samples. Decoding covers opening the file, reading its metadata and turning all its samples into floats. Every run starts the program anew, and C# compiles itself as it goes: once warm, it decodes this file in about 190 ms.

To repeat it once the page is [built](#get-started):

```sh
(cd blood && blood build cli --release -o ../build/adm-render)
dotnet build legacy/tools/RenderProbe -c Release
export ADM_PLAYER_DATA=build/site/data
build/adm-render demo build/demo.wav --as adm
node blood/tools/bench.mjs build/adm-render \
  legacy/tools/RenderProbe/bin/Release/net8.0/RenderProbe build/demo.wav
```

## Get started

The [web page](https://oulianov.github.io/adm-bw64-player/) needs nothing installed. It opens `.wav`, `.bw64` and `.rf64` files from your computer, and they stay there.

| System | Download |
|---|---|
| macOS 15+, Apple Silicon and Intel | [adm-player-macos.zip](https://github.com/oulianov/adm-bw64-player/releases/latest/download/adm-player-macos.zip) |
| Windows 10/11 x86-64 | [adm-player-windows-x64.zip](https://github.com/oulianov/adm-bw64-player/releases/latest/download/adm-player-windows-x64.zip) |
| Linux x86-64, glibc 2.38+ | [adm-player-linux-x64.tar.gz](https://github.com/oulianov/adm-bw64-player/releases/latest/download/adm-player-linux-x64.tar.gz) |
| Linux arm64, glibc 2.38+ | [adm-player-linux-arm64.tar.gz](https://github.com/oulianov/adm-bw64-player/releases/latest/download/adm-player-linux-arm64.tar.gz) |

The programs are not signed: [how to open them](https://github.com/oulianov/adm-bw64-player/releases/latest) the first time.

### Build it

[Install Blood](https://github.com/anomalyco/blood#get-started), then run:

```sh
git clone git@github.com:oulianov/adm-bw64-player.git && cd adm-bw64-player
git submodule update --init blood/vendor/blood-media
scripts/fetch-bear-data.sh              # impulse responses for the BEAR, 1.3 MB
(cd blood && blood pkg fetch)

blood/tools/build-desktop.sh build/packages   # the app, packed for this system
blood/tools/build-site.sh build/site          # the web page
```

| Platform | Needed to build |
|---|---|
| macOS 15+ | Xcode Command Line Tools 16.3+ |
| Linux x86-64, arm64 | Clang 19+, a Vulkan driver, `wgpu-native` v29 in `/usr/local`, `patchelf`, and the development packages for Wayland, XCB, xkbcommon, FreeType, HarfBuzz and Fontconfig. `zenity` to choose files |
| Windows 10/11 x86-64 | Clang 16+, Visual Studio Build Tools, Git Bash. Run `blood/tools/windows-packages.sh` in place of `blood pkg fetch` |
| Web page | Clang with the `wasm32` target, `wasm-ld` |

## Binaural renders

| Render | Available |
|---|---|
| BEAR | Always |
| Dodo | With `dodo.json`, and then the default |
| Apap | With `apap.json` and its WAVE files |

Dodo and Apap read their filters from `local/filters`, or from the folder in `ADM_PLAYER_FILTERS`. The filters are not part of this repository, the app or the web page.

## Command line

`adm-render` renders and edits files without playing them. `ADM_PLAYER_DATA` names the folder with its data files, such as `build/site/data`.

```sh
adm-render mix.wav out.wav --to 7.1.4 --as wave24
adm-render mix.wav out.flac --to Binaural --yaw 30 --as flac
# Source 10 to the front right: x, y and z, from -1 to 1
adm-render mix.wav moved.wav --as adm --place 10,0.5,1,0
```

## Limits

- Binaural needs a 48 kHz file. Other sample rates play in stereo.
- A device with fewer channels than the chosen output gets a mix down to two.
- Stereo and the BEAR leave out the LFE channel.
- Channel lock, divergence, zone exclusion and screen-related metadata are not rendered.

## Repository

| Directory | Contents |
|---|---|
| [`blood/engine/`](blood/engine/) | Metadata, renderers, export |
| [`blood/player/`](blood/player/) | Interface shared by the app and the page |
| [`blood/desktop/`](blood/desktop/) | App: window, drawing, files, and sound through Core Audio, WASAPI or ALSA |
| [`blood/web/`](blood/web/) | Page: WebGL room, audio worklet, and the worker that runs [`web_engine`](blood/web_engine/). [`web_ui`](blood/web_ui/) is the interface |
| [`blood/demo/`](blood/demo/) | The piece the player opens with, synthesised while it plays |
| [`blood/cli/`](blood/cli/) | `adm-render` |
| [`legacy/`](legacy/README.md) | The C# player the renderers come from |

To run the tests:

```sh
cd blood && export ADM_PLAYER_DATA=../build/site/data
blood test engine && blood test desktop
tools/same-sound.sh
```

Pushes to `main` build and test the app on every platform and publish the page. A tag such as `v1.0.0` makes a release.
