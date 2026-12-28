// Renders the sound ahead of what is played, or writes a file. The page talks to it with messages, and the blocks of
// sound go straight to the audio thread.
import { Engine, demoSource } from "./engine.js"

/** Samples per channel rendered at a time. */
const BLOCK = 1024
/**
 * How many blocks are kept ready beyond what the device takes at once, which on phones is four or more. A change is heard
 * after all of them, so it begins with the most and goes down to `LEAST` more than the device turns out to need.
 */
const LEAST = 5, MOST = 15
let spare = MOST, burst = 0
/** The fewest blocks the audio thread had left since a time, counted in samples it played. */
let fewest = Infinity, since = 0

let engine, source, module, data
let port = null
let output = { index: 0, channels: 2, fold: null }
let info = null
let first = 0, sent = 0, played = 0, turn = 0, ended = false

/** Reads a file the listener chose, a megabyte at a time. */
class FileSource {
  constructor(file) {
    this.file = file
    this.size = file.size
    this.reader = new FileReaderSync()
    this.start = 0
    this.part = new Uint8Array(0)
  }

  read(at, into) {
    if (at < this.start || at + into.length > this.start + this.part.length) {
      const size = Math.max(into.length, 1 << 20)
      this.part = new Uint8Array(this.reader.readAsArrayBuffer(this.file.slice(at, at + size)))
      this.start = at
    }
    const got = this.part.subarray(at - this.start, at - this.start + into.length)
    into.set(got)
    return got.length
  }
}

/** Writes to the page's private storage where there is one, as exports may be larger than the memory. */
class Target {
  static async open(name) {
    const target = new Target()
    try {
      const folder = await navigator.storage.getDirectory()
      for await (const old of folder.keys()) await folder.removeEntry(old).catch(() => {})
      target.entry = await folder.getFileHandle(name, { create: true })
      target.handle = await target.entry.createSyncAccessHandle()
    } catch {
      target.handle = null
      target.pages = []
      target.size = 0
    }
    return target
  }

  write(at, bytes) {
    if (this.handle) {
      if (this.handle.write(bytes, { at }) !== bytes.length) throw new Error("The storage is full.")
      return
    }
    for (let done = 0; done < bytes.length; ) {
      const page = Math.floor((at + done) / PAGE), from = (at + done) % PAGE
      const count = Math.min(PAGE - from, bytes.length - done)
      this.pages[page] ??= new Uint8Array(PAGE)
      this.pages[page].set(bytes.subarray(done, done + count), from)
      done += count
    }
    this.size = Math.max(this.size, at + bytes.length)
  }

  async file(type) {
    if (this.handle) {
      this.handle.flush()
      this.handle.close()
      return new Blob([await this.entry.getFile()], { type })
    }
    return new Blob(this.pages.map((page) => page ?? new Uint8Array(PAGE)), { type }).slice(0, this.size, type)
  }

  close() { this.handle?.close() }
}
const PAGE = 1 << 20

/**
 * What the Dodo and Apap render modes are read from, `FILTER_FILES` of the engine. They are not published, so a page has them
 * only when it is served from the machine they are on.
 */
const FILTERS = ["dodo.json", "apap.json", "apap-head.wav", "apap-early.wav", "apap-late.wav"]
const LOCAL = ["localhost", "127.0.0.1"].includes(self.location.hostname)

async function load(base) {
  const get = async (name) => {
    const answer = await fetch(new URL(name, base))
    if (!answer.ok) throw new Error(`${name} did not load.`)
    return answer
  }
  const filter = (name) => get(`filters/${name}`).then((answer) => answer.arrayBuffer()).then((buffer) => [name, new Uint8Array(buffer)], () => null)
  const [filters, compiled, common, design, bear] = await Promise.all([
    Promise.all((LOCAL ? FILTERS : []).map(filter)),
    get("engine.wasm").then((answer) => answer.arrayBuffer()).then((bytes) => WebAssembly.compile(bytes)),
    ...["2094_common_definitions.xml", "Design_5200_100_random.dat", "default_small.tf"].map((name) =>
      get(`data/${name}`).then((answer) => answer.arrayBuffer()).then((buffer) => new Uint8Array(buffer)))
  ])
  module = compiled
  data = { common, design, bear, filters: filters.filter(Boolean) }
}

/** Open a file, or the demo when there is none, with a new engine. The one before stays when it cannot be opened. */
function open(file, index, mode, sink) {
  const from = file ? new FileSource(file) : demoSource(module, data.common)
  const opened = new Engine(module, from, sink)
  const about = opened.open(data, index, mode)
  engine = opened
  source = from
  info = about
  first = sent = played = 0
}

/** Render to another output, and say when it is not the one asked for. Answers its number of channels. */
function change(index, mode) {
  const channels = engine.output(index, mode)
  const notice = engine.message()
  if (notice) postMessage({ type: "notice", text: notice })
  return channels
}

/** Forget what was rendered ahead and go on from where the engine is. */
function restart(next) {
  turn = next
  first = engine.position()
  sent = played = since = 0
  fewest = Infinity
  ended = false
  port?.postMessage({ turn })
  fill()
}

function fill() {
  if (!port || !info) return
  const ready = spare + burst
  while (!ended && sent - played < BLOCK * ready) {
    const at = engine.position()
    const block = new Float32Array(BLOCK * output.channels)
    const frames = engine.read(block)
    const levels = new Float32Array(info.channels)
    engine.levels(levels)
    ended = frames < BLOCK || at + frames >= info.length
    const heard = output.fold ? folded(block, output.fold) : block
    sent += BLOCK
    port.postMessage({ turn, at, frames, block: heard, levels, ready, last: ended }, [heard.buffer, levels.buffer])
  }
}

/** What the audio thread says it has played, and how much it has left. */
function hear(data) {
  if (data.turn !== turn) return
  played = data.played
  fewest = Math.min(fewest, data.left)
  if (data.low) spare = MOST
  else if (played - since < info.sampleRate * 5) return
  else spare = Math.min(Math.max(spare + LEAST - fewest, LEAST), MOST)
  fewest = Infinity
  since = played
}

function folded(block, gains) {
  const channels = gains.length / 2
  const pair = new Float32Array(BLOCK * 2)
  for (let i = 0; i < BLOCK; i++) {
    let left = 0, right = 0
    for (let c = 0; c < channels; c++) {
      const x = block[i * channels + c]
      left += x * gains[2 * c]
      right += x * gains[2 * c + 1]
    }
    pair[2 * i] = left
    pair[2 * i + 1] = right
  }
  return pair
}

const CONTAINERS = { BW64: "BW64", RF64: "RF64", riff: "Wave64" }
const TYPES = [["wav", "audio/wav"], ["wav", "audio/wav"], ["wav", "audio/wav"], ["flac", "audio/flac"]]
let stopped = false

/** Write the file as edited, or an output of it. This worker does nothing else. */
async function write({ file, name, format, index, mode, edits, label }) {
  const [ending, type] = TYPES[format]
  const target = await Target.open(`export.${ending}`)
  try {
    open(file, index, mode, target)
    for (const [item, numbers] of edits) engine.edit(item, numbers)
    engine.startExport(format)
    let told = 0
    for (let done = 0; done < 2; ) {
      done = engine.stepExport()
      if (performance.now() - told > 100) {
        told = performance.now()
        postMessage({ type: "writing", done: Math.min(done, 1) })
        // Let a message to stop come in
        await new Promise((next) => setTimeout(next))
        if (stopped) return target.close()
      }
    }
    postMessage({ type: "written", blob: await target.file(type), name: `${name}${label}.${ending}`, report: engine.report() })
  } catch (error) {
    target.close()
    throw error
  }
}

const actions = {
  async load({ base }) {
    await load(base)
    postMessage({ type: "loaded" })
  },
  open({ file, index, mode }) {
    open(file, index, mode)
    const mark = new Uint8Array(4)
    source.read(0, mark)
    postMessage({
      type: "opened", info, container: CONTAINERS[new TextDecoder().decode(mark)] ?? "WAVE",
      axml: engine.chunk("axml"), chna: engine.chunk("chna"), common: data.common, modes: engine.modes()
    })
  },
  /** Send the sound of an output to an audio thread that plays `channels` of them. */
  play({ to, turn, index, mode, channels, atOnce }) {
    const own = change(index, mode)
    // What was rendered ahead for the output before is not heard
    engine.seek(Math.min(first + played, info.length))
    output = { index, channels: own, fold: channels < own ? engine.fold(index, own) : null }
    port?.close()
    port = to
    port.onmessage = ({ data }) => {
      hear(data)
      attempt(fill)
    }
    burst = Math.ceil(atOnce / BLOCK)
    restart(turn)
  },
  /** Change the output before anything plays. */
  output({ index, mode }) { change(index, mode) },
  seek({ sample, turn }) {
    engine.seek(sample)
    restart(turn)
  },
  edit({ item, numbers }) { engine.edit(item, numbers) },
  listen({ channels }) { engine.listen(channels) },
  head({ yaw, pitch }) { engine.head(yaw, pitch) },
  write,
  stop() { stopped = true }
}

async function attempt(action, message) {
  try {
    await action(message)
  } catch (error) {
    postMessage({ type: "failed", during: message?.type, message: error.message })
  }
}

onmessage = ({ data }) => attempt(actions[data.type], data)
