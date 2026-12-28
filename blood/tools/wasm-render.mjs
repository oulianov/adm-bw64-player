// Renders a file with the WebAssembly engine, to compare it with the native one:
//   node tools/wasm-render.mjs engine.wasm in.wav out [output number] [raw|adm|wave24|float|flac] [render mode number] [item,x,y,z]
// An input called `demo` is the piece the player opens with. The data files are looked for in the folder named by ADM_PLAYER_DATA,
// and the filters of the Dodo (1) and Apap (2) render modes in the one named by ADM_PLAYER_FILTERS.
import fs from "node:fs"
import { Engine, FORMATS, demoSource } from "../web/engine.js"

const [wasm, input, output, number = "0", format = "raw", mode = "0", place] = process.argv.slice(2)
const folder = process.env.ADM_PLAYER_DATA ?? "data"
const out = fs.openSync(output, "w")
const sink = { write: (at, data) => fs.writeSync(out, data, 0, data.length, at) }
const load = (name) => new Uint8Array(fs.readFileSync(`${folder}/${name}`))
const data = { common: load("2094_common_definitions.xml"), design: load("Design_5200_100_random.dat"), bear: load("default_small.tf"), filters: [] }
const filters = process.env.ADM_PLAYER_FILTERS
if (filters) for (const name of fs.readdirSync(filters).filter((name) => /\.(json|wav)$/.test(name))) data.filters.push([name, new Uint8Array(fs.readFileSync(`${filters}/${name}`))])
const module = new WebAssembly.Module(fs.readFileSync(wasm))
const file = input === "demo" ? null : fs.openSync(input)
const source = file ? { size: fs.fstatSync(file).size, read: (at, into) => fs.readSync(file, into, 0, into.length, at) } : demoSource(module, data.common)
const engine = new Engine(module, source, sink)
let started = performance.now()
const info = engine.open(data, Number(number), Number(mode))
console.error(`opened in ${(performance.now() - started).toFixed(0)} ms`, info, engine.message(), `axml ${engine.chunk("axml").length} bytes`)
if (place) {
  const [item, x, y, z] = place.split(",").map(Number)
  engine.edit(item, [1, x, y, z, 0, 1, -1, -1])
}
started = performance.now()
if (format === "raw") {
  const channels = engine.output(Number(number), Number(mode))
  const block = new Float32Array(1024 * channels)
  let slowest = 0
  for (let at = 0, frames; ; at += frames * channels * 4) {
    const before = performance.now()
    frames = engine.read(block)
    slowest = Math.max(slowest, performance.now() - before)
    if (!frames) break
    fs.writeSync(out, block.subarray(0, frames * channels), 0, frames * channels * 4, at)
  }
  console.error(`slowest block ${slowest.toFixed(1)} ms`)
} else {
  engine.startExport(FORMATS[format])
  while (engine.stepExport() < 2);
  console.error(engine.report())
}
const spent = (performance.now() - started) / 1000
console.error(`${(info.length / info.sampleRate / spent).toFixed(0)} times real time, ${(engine.exports.memory.buffer.byteLength / 1e6).toFixed(0)} MB of memory`)
