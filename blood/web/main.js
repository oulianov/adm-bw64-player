// The page: runs the interface and the room each frame, plays what the worker renders, and does what the listener asks.
import { start } from "./blood-ui/host.js"
import { FORMATS, lend } from "./engine.js"
import { Room } from "./room.js"

const LABELS = ["Binaural", "Stereo", "5.1", "7.1", "5.1.2", "5.1.4", "7.1.2", "7.1.4", "9.1.4", "9.1.6", "22.2"]
const MODES = ["", " Dodo", " Apap"]
const DEMO = "Orbit"
/** As in player/model.blood. */
const LINKS = ["https://github.com/anomalyco/blood", "https://github.com/oulianov/adm-bw64-player"]

const surface = document.getElementById("surface")
const picker = document.getElementById("picker")
const ui = await start({ module: "ui.wasm", captureScroll: true, driven: true })
const { exports, handle } = ui.window
const room = Room.on(document.getElementById("room"))
const encode = (text) => new TextEncoder().encode(text)

/** What is open: the file, or null for the demo, and what was changed about it. */
let open = { file: null, name: DEMO, sampleRate: 48000, length: 0, edits: new Map() }
let output = 0, mode = 0
let sound = null
let playing = false
let volume = 1
let position = 0, levels = new Float32Array(0)
let asked = null
let exporter = null

const tell = (text) => lend(exports, [encode(text)], (...at) => exports.ui_notice(handle, ...at))
const writing = (state, done = 0, text = "") => lend(exports, [encode(text)], (...at) => exports.ui_writing(handle, state, done, ...at))

const worker = new Worker(new URL("worker.js", import.meta.url), { type: "module" })
worker.onerror = (event) => tell(event.message || "The player could not start.")
worker.postMessage({ type: "load", base: new URL(".", import.meta.url).href })
worker.onmessage = ({ data }) => {
  if (data.type === "loaded") return load(null)
  if (data.type === "opened") return opened(data)
  if (data.type === "notice") return tell(data.text)
  if (data.type === "failed") {
    if (data.during === "open") asked = null
    else pause()
    tell(data.message)
  }
}

function load(file) {
  asked = { file, name: file ? file.name : DEMO }
  worker.postMessage({ type: "open", file, index: output, mode })
}

async function opened({ info, container, axml, chna, common, modes }) {
  const { file, name } = asked
  pause()
  open = { file, name, sampleRate: info.sampleRate, length: info.length, edits: new Map() }
  position = 0
  levels = new Float32Array(info.channels)
  const numbers = Float64Array.of(info.sampleRate, info.channels, info.length, info.bits, info.isFloat ? 1 : 0, info.mask)
  lend(exports, [encode(name), axml, chna, common, encode(container), numbers], (...at) => exports.ui_show_file(handle, ...at))
  lend(exports, [modes], (...at) => exports.ui_modes(handle, ...at))
  if (sound && sound.context.sampleRate !== info.sampleRate) {
    await sound.context.close()
    sound = null
  }
  if (sound) connect()
}

/** Open the sound device. Browsers only let the listener start it. */
async function listen() {
  const context = new AudioContext({ sampleRate: open.sampleRate, latencyHint: "playback" })
  sound = { context, gain: context.createGain(), node: null }
  sound.gain.gain.value = volume
  sound.gain.connect(context.destination)
  await context.audioWorklet.addModule(new URL("speaker.js", import.meta.url))
  connect()
}

/** Play an output of what is open, with as many channels as the device has. */
function connect() {
  const { context, gain } = sound
  const wanted = CHANNELS[output]
  const channels = context.destination.maxChannelCount >= wanted ? wanted : 2
  sound.node?.disconnect()
  context.destination.channelCount = channels
  for (const part of [context.destination, gain]) {
    part.channelCountMode = "explicit"
    part.channelInterpretation = "discrete"
  }
  gain.channelCount = channels
  const node = new AudioWorkletNode(context, "speaker", { numberOfInputs: 0, outputChannelCount: [channels] })
  const { port1, port2 } = new MessageChannel()
  sound.node = node
  node.port.postMessage(port1, [port1])
  node.port.onmessage = ({ data }) => {
    if (node !== sound?.node) return
    if (data.ended !== undefined) return ended()
    position = data.at
    levels = data.levels
  }
  node.connect(gain)
  tell(channels < wanted ? `This device plays ${context.destination.maxChannelCount} channels, so ${LABELS[output]} is mixed down to 2.` : "")
  worker.postMessage({ type: "play", to: port2, index: output, mode, channels }, [port2])
}
const CHANNELS = [2, 2, 6, 8, 8, 10, 10, 12, 14, 16, 24]

async function play() {
  playing = true
  try {
    if (!sound) await listen()
    if (playing) await sound.context.resume()
  } catch (error) {
    playing = false
    tell(error.message)
  }
}

function pause() {
  playing = false
  sound?.context.suspend()
}

function ended() {
  pause()
  seek(0)
}

function seek(sample) {
  position = sample
  levels.fill(0)
  worker.postMessage({ type: "seek", sample })
}

/** Write a file with a worker of its own, while this one plays on. */
function save(format, index, mode) {
  if (exporter) return
  exporter = new Worker(new URL("worker.js", import.meta.url), { type: "module" })
  writing(1, 0)
  const finish = (state, text) => {
    exporter.terminate()
    exporter = null
    writing(state, 0, text)
  }
  exporter.onerror = (event) => finish(3, event.message || "The export stopped.")
  exporter.onmessage = ({ data }) => {
    if (data.type === "loaded") {
      const { file, name, edits } = open
      const label = format === FORMATS.adm ? (edits.size ? " (edited)" : " (copy)") : ` (${LABELS[index]}${index === 0 ? MODES[mode] : ""})`
      exporter.postMessage({ type: "write", file, name: name.replace(/\.[^.]+$/, ""), format, index, mode, edits: [...edits], label })
    } else if (data.type === "writing") {
      writing(1, data.done)
    } else if (data.type === "failed") {
      finish(3, data.message)
    } else {
      const link = document.createElement("a")
      link.href = URL.createObjectURL(data.blob)
      link.download = data.name
      link.click()
      setTimeout(() => URL.revokeObjectURL(link.href), 60_000)
      finish(2, summary(data.report))
    }
  }
  exporter.postMessage({ type: "load", base: new URL(".", import.meta.url).href })
}

function summary({ loudness, truePeak, clipped }) {
  const parts = []
  if (loudness !== null) parts.push(`${loudness.toFixed(1)} LUFS`)
  if (truePeak !== null) parts.push(`${truePeak.toFixed(1)} dBTP`)
  const measured = parts.length ? `Written, ${parts.join(", ")}.` : "Written."
  return clipped ? `${measured} ${clipped} samples were too loud and are clipped.` : measured
}

/** What the listener asked for, in the order of `ui_commands` in web_ui/surface.blood. */
const actions = [
  () => picker.click(),
  () => load(null),
  () => play(),
  () => pause(),
  ([sample]) => seek(sample),
  ([index, renderer]) => {
    output = index
    mode = renderer
    if (sound) connect()
    else worker.postMessage({ type: "output", index, mode })
  },
  ([item, ...numbers]) => {
    open.edits.set(item, numbers)
    worker.postMessage({ type: "edit", item, numbers })
  },
  (channels) => worker.postMessage({ type: "listen", channels }),
  ([yaw, pitch]) => worker.postMessage({ type: "head", yaw, pitch }),
  ([gain]) => {
    volume = gain
    sound?.gain.gain.setTargetAtTime(gain, sound.context.currentTime, 0.015)
  },
  ([format, index, renderer]) => save(format, index, renderer),
  () => {
    exporter?.terminate()
    exporter = null
    writing(0)
  },
  ([link]) => window.open(LINKS[link], "_blank", "noopener")
]

/** Memory of the module that is filled each frame. */
class Shared {
  constructor(Type, length) {
    this.Type = Type
    this.grow(length)
  }

  grow(length) {
    this.length = length
    this.pointer = exports.blood_alloc(length * this.Type.BYTES_PER_ELEMENT, 16) >>> 0
  }

  get view() { return new this.Type(exports.memory.buffer, this.pointer, this.length) }

  /** Let the module fill it, with more room when it says it needs that. */
  fill(call) {
    let count = call(this.pointer, this.length) >>> 0
    if (count > this.length) {
      exports.blood_free(this.pointer, this.length * this.Type.BYTES_PER_ELEMENT)
      this.grow(count)
      count = call(this.pointer, this.length) >>> 0
    }
    return this.view.subarray(0, count)
  }
}
const commands = new Shared(Float64Array, 4096)
const scene = new Shared(Float32Array, 65536)

function obey() {
  const numbers = commands.fill((at, size) => exports.ui_commands(handle, at, size)).slice()
  for (let at = 0; at < numbers.length; at += 2 + numbers[at + 1]) actions[numbers[at]]([...numbers.subarray(at + 2, at + 2 + numbers[at + 1])])
}

let last = performance.now()
function frame(now) {
  const elapsed = Math.min(Math.max(now - last, 0) / 1000, 0.1)
  last = now
  lend(exports, [levels], (...at) => exports.ui_tick(handle, position, playing, ...at, elapsed))
  // A block's peak is shown once; the interface lets it fall
  levels.fill(0)
  ui.send()
  obey()
  if (room) room.draw(scene.fill((at, size) => exports.ui_room(handle, at, size)), surface.clientWidth, surface.clientHeight, Math.min(devicePixelRatio || 1, 2))
  requestAnimationFrame(frame)
}
requestAnimationFrame(frame)

picker.addEventListener("change", () => {
  if (picker.files[0]) load(picker.files[0])
  picker.value = ""
})
addEventListener("dragover", (event) => event.preventDefault())
addEventListener("drop", (event) => {
  event.preventDefault()
  const file = event.dataTransfer?.files[0]
  if (file) load(file)
})
