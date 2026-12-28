// Times the Blood engine against the C# one it was ported from, and draws the result:
//   node tools/bench.mjs adm-render RenderProbe mix.wav chart.svg
// Both render the file to binaural with the BEAR, in blocks of 1024 samples, and write nothing. They take turns, and the
// median of 9 runs counts. The first program is `blood build cli --release`, the second legacy/tools/RenderProbe in Release.
import { spawn } from "node:child_process"
import fs from "node:fs"
import os from "node:os"

const RUNS = 9, DEADLINE = 1024 / 48
const [blood, csharp, file, chart] = process.argv.slice(2)

/** From the launch of a program to its first block, its speed, and its slowest block. */
function run(program, args) {
  return new Promise((done, failed) => {
    const launched = performance.now()
    let first = 0, said = ""
    const child = spawn(program, args, { stdio: ["ignore", "ignore", "pipe"] })
    child.stderr.on("data", (data) => {
      said += data
      if (!first && said.includes("first")) first = performance.now() - launched
    })
    child.on("error", failed)
    child.on("close", () => {
      const [speed, slowest] = said.trim().split("\n").at(-1).split(" ").map(Number)
      if (first && speed && slowest) done([speed, slowest, first])
      else failed(new Error(said))
    })
  })
}
const median = (values) => values.toSorted((a, b) => a - b)[values.length >> 1]

const runs = { blood: [], csharp: [] }
for (let i = 0; i < RUNS; i++) {
  runs.blood.push(await run(blood, [file, os.devNull, "--as", "none"]))
  runs.csharp.push(await run(csharp, [file, "--time", "Binaural"]))
}
const [ours, theirs] = [runs.blood, runs.csharp].map((all) => [0, 1, 2].map((i) => median(all.map((one) => one[i]))))

const digits = (x) => x.toFixed(x < 10 ? 1 : 0)
const rows = [
  { name: "Render speed", unit: "× real time", better: "faster", by: ours[0] / theirs[0] },
  { name: "Slowest block", unit: " ms", note: `a block plays for ${digits(DEADLINE)} ms`, better: "shorter", by: theirs[1] / ours[1] },
  { name: "Launch to first block", unit: " ms", better: "sooner", by: theirs[2] / ours[2] }
]
rows.forEach((row, i) => console.log(`${row.name}: Blood ${digits(ours[i])}${row.unit}, C# ${digits(theirs[i])}${row.unit}, ${digits(row.by)} times ${row.better}`))
console.log(`${os.cpus()[0].model}, load ${os.loadavg()[0].toFixed(1)}`)

if (chart) {
  const WIDE = 760, TALL = 96, LEFT = 24, FROM = 92, FULL = 420
  const text = (x, y, size, color, content, more = "") => `<text x="${x}" y="${y}" font-size="${size}" fill="${color}"${more}>${content}</text>`
  const body = rows.map((row, i) => {
    const y = 20 + i * TALL, most = Math.max(ours[i], theirs[i])
    const bar = (at, label, value, color, ink, weight) => {
      const long = Math.max(2, value / most * FULL)
      return text(LEFT, at + 14, 13, ink, label, weight) + `<rect x="${FROM}" y="${at}" width="${long.toFixed(1)}" height="18" fill="${color}"/>` + text(FROM + long + 8, at + 14, 13, ink, digits(value) + row.unit, weight)
    }
    return text(LEFT, y + 12, 13, "#f4ede4", row.name) + (row.note ? text(LEFT + 118, y + 12, 12, "#8a827b", row.note) : "")
      + bar(y + 22, "Blood", ours[i], "#dc2626", "#ff5a5a", ' font-weight="700"') + bar(y + 46, "C#", theirs[i], "#57514c", "#a8a099", "")
      + text(WIDE - LEFT, y + 48, 24, "#ff5a5a", `${digits(row.by)}×`, ' font-weight="700" text-anchor="end"') + text(WIDE - LEFT, y + 64, 12, "#a8a099", row.better, ' text-anchor="end"')
  }).join("\n")
  const about = rows.map((row, i) => `${row.name}: Blood ${digits(ours[i])}${row.unit}, C# ${digits(theirs[i])}${row.unit}.`).join(" ")
  fs.writeFileSync(chart, `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 ${WIDE} ${20 + rows.length * TALL}" role="img" aria-label="${about}" font-family="ui-monospace, SFMono-Regular, Menlo, Consolas, monospace">
<rect width="100%" height="100%" rx="6" fill="#0a0a0a"/>
${body}
</svg>
`)
}
