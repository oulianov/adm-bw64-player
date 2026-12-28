// The engine's WebAssembly module with a JavaScript face. It reads its file through `source` and writes exports
// through `sink`, both of which must answer at once, so it lives in a worker.

const text = new TextDecoder()
const bytes = new TextEncoder()

export const FORMATS = { adm: 0, wave24: 1, float: 2, flac: 3 }
/** What the Dodo and Apap render modes are read from, `FILTER_FILES` of the engine. */
export const DODO_FILES = ["dodo.json"]
export const APAP_FILES = ["apap.json", "apap-head.wav", "apap-early.wav", "apap-late.wav"]

/** Copy arrays into a module for the length of a call, which gets where each is and its length. */
export function lend({ blood_alloc, blood_free, memory }, parts, call) {
  const lent = parts.map((part) => {
    const pointer = blood_alloc(Math.max(part.byteLength, 1), 16) >>> 0
    if (!pointer) throw new Error("Out of memory.")
    new Uint8Array(memory.buffer, pointer, part.byteLength).set(new Uint8Array(part.buffer, part.byteOffset, part.byteLength))
    return { pointer, part }
  })
  try {
    return call(...lent.flatMap(({ pointer, part }) => [pointer, part.length]))
  } finally {
    for (const { pointer, part } of lent) blood_free(pointer, Math.max(part.byteLength, 1))
  }
}

export class Engine {
  /**
   * @param {WebAssembly.Module} module
   * @param {{ size: number, read(at: number, into: Uint8Array): number }} source
   * @param {{ write(at: number, data: Uint8Array): void }} [sink]
   */
  constructor(module, source, sink) {
    this.exports = new WebAssembly.Instance(module, {
      env: {
        host_size: () => source.size,
        host_read: (at, pointer, length) => {
          try {
            return source.read(at, new Uint8Array(this.exports.memory.buffer, pointer >>> 0, length >>> 0))
          } catch (error) {
            console.error(error)
            return -1
          }
        },
        host_write: (at, pointer, length) => {
          try {
            sink.write(at, new Uint8Array(this.exports.memory.buffer, pointer >>> 0, length >>> 0))
            return 1
          } catch (error) {
            console.error(error)
            return 0
          }
        }
      }
    }).exports
    this.exports.__wasm_call_ctors?.()
    this.handle = this.exports.engine_new()
    this.block = null
  }

  lend(parts, call) { return lend(this.exports, parts, call) }

  /** Let the module fill an array. */
  fill(array, call) {
    const { blood_alloc, blood_free, memory } = this.exports
    const pointer = blood_alloc(Math.max(array.byteLength, 1), 16) >>> 0
    if (!pointer) throw new Error("Out of memory.")
    try {
      const result = call(pointer, array.length)
      new Uint8Array(array.buffer, array.byteOffset, array.byteLength).set(new Uint8Array(memory.buffer, pointer, array.byteLength))
      return result
    } finally {
      blood_free(pointer, Math.max(array.byteLength, 1))
    }
  }

  message() {
    const room = new Uint8Array(1024)
    const length = this.fill(room, (pointer, size) => this.exports.engine_message(this.handle, pointer, size))
    return text.decode(room.subarray(0, Math.min(length, room.length)))
  }

  check(good) {
    if (!good) throw new Error(this.message() || "The engine stopped.")
  }

  /** Hand over files of the render modes, each with its name. The mode of files that come later can be chosen from then on. */
  filters(files) {
    for (const [name, contents] of files) this.lend([bytes.encode(name), contents], (...at) => this.exports.engine_filter(this.handle, ...at))
  }

  /**
   * `data` holds the files `common`, `design` and `bear`, and in `filters` those of the other render modes.
   * `reach` is how many blocks `back` can go back over.
   */
  open(data, output, mode, reach = 0) {
    this.filters(data.filters)
    this.check(this.lend([data.common, data.design, data.bear], (...at) => this.exports.engine_open(this.handle, ...at, output, mode, reach)))
    const [sampleRate, channels, length, bits, isFloat, mask] = this.info()
    return { sampleRate, channels, length, bits, isFloat: isFloat !== 0, mask }
  }

  info() {
    const numbers = new Float64Array(6)
    this.fill(numbers, (pointer, size) => this.exports.engine_info(this.handle, pointer, size))
    return numbers
  }

  /** The numbers of the render modes there are to choose from. */
  modes() {
    const modes = new Uint8Array(8)
    return modes.slice(0, this.fill(modes, (pointer, size) => this.exports.engine_modes(this.handle, pointer, size)))
  }

  chunk(name) {
    const size = this.lend([bytes.encode(name)], (at, length) => this.exports.engine_chunk(this.handle, at, length, 0, 0)) >>> 0
    const data = new Uint8Array(size)
    if (size) this.lend([bytes.encode(name)], (at, length) => this.fill(data, (pointer, room) => this.exports.engine_chunk(this.handle, at, length, pointer, room)))
    return data
  }

  /** Render the next samples into `target`, channels interleaved. Answers how many came before the end of the file. */
  read(target) {
    const { blood_alloc, blood_free, memory } = this.exports
    if (this.block?.length !== target.length) {
      if (this.block) blood_free(this.block.pointer, this.block.length * 4)
      this.block = { pointer: blood_alloc(target.length * 4, 16) >>> 0, length: target.length }
    }
    const frames = this.exports.engine_read(this.handle, this.block.pointer, target.length)
    this.check(frames >= 0)
    target.set(new Float32Array(memory.buffer, this.block.pointer, target.length))
    return frames
  }

  seek(sample) { this.exports.engine_seek(this.handle, sample) }
  position() { return this.exports.engine_position(this.handle) }
  /** How many samples there are until the next block begins. */
  due() { return this.exports.engine_due(this.handle) }
  /** Go back to where a block began, to render on from there with what has changed since. False when it cannot. */
  back(sample) { return this.exports.engine_back(this.handle, sample) !== 0 }
  head(yaw, pitch) { this.exports.engine_head(this.handle, yaw, pitch) }
  edit(item, numbers) { this.lend([Float64Array.from(numbers)], (at, length) => this.exports.engine_edit(this.handle, item, at, length)) }
  listen(channels) { this.lend([Uint8Array.from(channels)], (at, length) => this.exports.engine_listen(this.handle, at, length)) }
  levels(target) { this.fill(target, (pointer, size) => this.exports.engine_levels(this.handle, pointer, size)) }

  /** Answers the output's number of channels. */
  output(index, mode) {
    const channels = this.exports.engine_output(this.handle, index, mode)
    this.check(channels > 0)
    return channels
  }

  /** What each channel of an output adds to the left and right of a device with two channels, in pairs. */
  fold(index, channels) {
    const gains = new Float32Array(2 * channels)
    this.fill(gains, (pointer, size) => this.exports.engine_fold(index, pointer, size))
    return gains
  }

  startExport(format) { this.check(this.exports.engine_export(this.handle, format)) }

  /** Answers how much is done, from 0 to 1, and 2 when the file is complete. */
  stepExport() {
    const done = this.exports.engine_export_step(this.handle)
    this.check(done >= 0)
    return done
  }

  report() {
    const numbers = new Float64Array(3)
    this.fill(numbers, (pointer, size) => this.exports.engine_export_report(this.handle, pointer, size))
    const [loudness, truePeak, clipped] = numbers
    return { loudness: loudness > -1000 ? loudness : null, truePeak: truePeak > -1000 ? truePeak : null, clipped }
  }
}

/** The piece the player opens with, as a source for an engine. Its audio is made when it is read. */
export function demoSource(module, common) {
  const maker = new Engine(module, { size: 0, read: () => 0 })
  const { demo_new, demo_size, demo_read } = maker.exports
  const handle = maker.lend([common], (at, length) => demo_new(at, length))
  if (!handle) throw new Error("The demo could not be made.")
  return {
    size: demo_size(handle),
    read: (at, into) => {
      // `into` is memory of the other module, which stays where it is during the call
      const part = new Uint8Array(into.length)
      const got = maker.fill(part, (pointer, size) => demo_read(handle, at, pointer, size))
      into.set(part.subarray(0, got))
      return got
    }
  }
}
