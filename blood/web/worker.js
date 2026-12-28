// Renders the sound ahead of what is played, or writes a file. The page talks to it with messages, and the blocks of
// sound go straight to the audio thread.
import { APAP_FILES, DODO_FILES, Engine, demoSource } from "./engine.js"

/** Samples per channel rendered at a time. */
const BLOCK = 1024
/** How many blocks are kept ready beyond what the device takes at once, which on phones is four or more. */
const SPARE = 15
/** How many blocks the engine can go back over to render them again with a change. */
const REACH = 24
/** A change waits when fewer blocks than this, beyond what the device takes at once, would be left meanwhile. */
const LOW = 2

let engine, source, module, data
let port = null
let output = { index: 0, channels: 2, fold: null }
let info = null
let turn = 0
/** Blocks are counted from the start of the sound: where the first begins and its length, the next one to render, how many
 * the audio thread was sent, and whether the last of the piece is among those rendered. */
let first = 0, opening = 0, next = 0, sent = 0, over = false
/** The last block the audio thread began, when it said so, whether it waits for all that is to be ready, and how many blocks
 * the device takes at once, which it does every so many milliseconds. */
let begun = -1, begunAt = 0, waiting = true, burst = 1, interval = 0
/** A change is heard in new versions of blocks sent before. The number of this version, and that of each block's newest. */
let version = 0, versions = []
/** The first blocks of a new version, which are sent together, and the first block that has every change. */
let held = null, stale = 0
/** Milliseconds it takes to render a block, on average. */
let cost = 0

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

/** The number of the Apap render mode, and what comes to pass once its files are there. */
const APAP = 2
let apap

async function load(base) {
  const get = async (name) => {
    const answer = await fetch(new URL(name, base))
    if (!answer.ok) throw new Error(`${name} did not load.`)
    return answer
  }
  const read = async (name) => new Uint8Array(await (await get(`data/${name}`)).arrayBuffer())
  const filters = (names) => Promise.all(names.map(async (name) => [name, await read(`filters/${name}`)]))
  const [dodo, compiled, common, design, bear] = await Promise.all([
    filters(DODO_FILES),
    get("engine.wasm").then((answer) => answer.arrayBuffer()).then((bytes) => WebAssembly.compile(bytes)),
    ...["2094_common_definitions.xml", "Design_5200_100_random.dat", "default_small.tf"].map(read)
  ])
  module = compiled
  data = { common, design, bear, filters: dodo }
  // These are larger than all the rest, so the player opens without them
  apap = filters(APAP_FILES).then((files) => {
    data.filters.push(...files)
    if (!engine) return
    engine.filters(files)
    postMessage({ type: "modes", modes: engine.modes() })
  })
  apap.catch(() => postMessage({ type: "notice", text: "The Apap render mode did not load." }))
}

/** Open a file, or the demo when there is none, with a new engine. The one before stays when it cannot be opened. */
function open(file, index, mode, { sink, reach } = {}) {
  const from = file ? new FileSource(file) : demoSource(module, data.common)
  const opened = new Engine(module, from, sink)
  const about = opened.open(data, index, mode, reach)
  engine = opened
  source = from
  info = about
  first = 0
  begun = -1
  // What played the file before does not play this one
  port?.close()
  port = null
}

/** Render to another output, and say when it is not the one asked for. Answers its number of channels. */
function change(index, mode) {
  const channels = engine.output(index, mode)
  const notice = engine.message()
  if (notice) postMessage({ type: "notice", text: notice })
  return channels
}

/** The sample a block begins at. */
const place = (index) => index === 0 ? first : first + opening + (index - 1) * BLOCK

/** Forget what was rendered ahead and go on from where the engine is. */
function restart(now) {
  turn = now
  first = engine.position()
  opening = next = sent = stale = version = 0
  begun = -1
  versions = []
  held = null
  over = false
  waiting = true
  port?.postMessage({ turn })
  again()
}

/** The audio thread began a block, or has none left and waits. */
function hear(data) {
  if (data.turn !== turn) return
  waiting = data.begun === undefined
  if (!waiting) {
    begun = data.begun
    begunAt = performance.now()
  }
  again()
}

/** Render the next block when it is time to, and come back for the one after it. */
function fill() {
  if (!port || !info) return
  if (stale > begun + 1 && !held) goBack()
  if (over || next - begun > SPARE + burst) return
  render()
  again()
}
const { port1: called, port2: caller } = new MessageChannel()
let calling = false
/** Call `fill` once every message that is here already was read: what it does depends on the last of them. */
function again() {
  if (calling) return
  calling = true
  caller.postMessage(null)
}
called.onmessage = () => {
  calling = false
  attempt(fill)
}

function render() {
  const start = performance.now()
  const at = engine.position(), size = engine.due()
  const samples = new Float32Array(size * output.channels)
  const frames = engine.read(samples)
  const levels = new Float32Array(info.channels)
  engine.levels(levels)
  over = frames < size || at + frames >= info.length
  if (next === 0) opening = size
  const block = output.fold ? folded(samples, output.fold) : samples
  const message = { turn, index: next, version, after: versions[next - 1], at, frames, block, levels, ready: SPARE + burst, last: over }
  versions[next++] = version
  cost += (performance.now() - start - cost) / (cost ? 8 : 1)
  if (!held) return send(message)
  held.push(message)
  if (held.length < burst && !over) return
  held.forEach(send)
  held = null
}

function send(message) {
  sent = Math.max(sent, message.index + 1)
  port.postMessage(message, [message.block.buffer, message.levels.buffer])
}

/** Have a change heard as soon as it can be. */
function changed() {
  stale = next
  again()
}

/**
 * Go back to the first block that the audio thread will not have begun when its new version gets there. The device takes
 * several at once on phones, and then new versions of them all have to be there.
 */
function goBack() {
  const length = BLOCK / info.sampleRate * 1000, ready = sent - begun - 1
  // What is ready has to last until it is replaced
  if (waiting ? ready < SPARE + burst : ready * (1 - cost / length) < burst + LOW) return
  const passed = performance.now() - begunAt
  // After a long time without a word, nothing plays
  const left = passed > 3 * interval ? Infinity : interval - passed
  const from = begun + 1 + (left < burst * cost * 1.3 + 3 ? burst : 0)
  if (stale > from) {
    // Should the new version come too late, there has to be enough of this one to fade from
    if (next <= from + burst && !over) return
    if (engine.back(place(from))) {
      next = from
      version++
      held = []
      over = false
    }
  }
  stale = 0
}

function folded(block, gains) {
  const channels = gains.length / 2, length = block.length / channels
  const pair = new Float32Array(length * 2)
  for (let i = 0; i < length; i++) {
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
  if (index === 0 && mode === APAP) await apap
  const target = await Target.open(`export.${ending}`)
  try {
    open(file, index, mode, { sink: target })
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
    open(file, index, mode, { reach: REACH })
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
    engine.seek(place(Math.max(begun, 0)))
    output = { index, channels: own, fold: channels < own ? engine.fold(index, own) : null }
    port?.close()
    port = to
    port.onmessage = ({ data }) => hear(data)
    burst = Math.max(Math.ceil(atOnce / BLOCK), 1)
    interval = Math.max(atOnce, BLOCK) / info.sampleRate * 1000
    restart(turn)
  },
  /** Change the output before anything plays. */
  output({ index, mode }) { change(index, mode) },
  seek({ sample, turn }) {
    engine.seek(sample)
    restart(turn)
  },
  edit({ item, numbers }) {
    engine.edit(item, numbers)
    changed()
  },
  listen({ channels }) {
    engine.listen(channels)
    changed()
  },
  head({ yaw, pitch }) {
    engine.head(yaw, pitch)
    changed()
  },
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
