// Times the Blood engine against the C# one it was ported from, and draws the result:
//   node tools/bench.mjs adm-render RenderProbe mix.wav chart.svg
// Both read the whole file, then render it to binaural with the BEAR, in blocks of 1024 samples, and write nothing. They take
// turns, and the median of 9 runs counts. The first program is `blood build cli --release`, the second legacy/tools/RenderProbe in Release.
import { spawnSync } from "node:child_process"
import fs from "node:fs"
import os from "node:os"

const RUNS = 9
const [blood, csharp, file, chart] = process.argv.slice(2)

/** The speed of a program, and how many milliseconds it took to read the file. */
function run(program, args) {
  const { stderr, error } = spawnSync(program, args, { stdio: ["ignore", "ignore", "pipe"], encoding: "utf8" })
  if (error) throw error
  const said = stderr.trim().split("\n").map(Number)
  if (said.length !== 2 || !said.every((x) => x > 0)) throw new Error(stderr)
  return [said[1], said[0]]
}
const median = (values) => values.toSorted((a, b) => a - b)[values.length >> 1]

const runs = { blood: [], csharp: [] }
for (let i = 0; i < RUNS; i++) {
  runs.blood.push(run(blood, [file, os.devNull, "--as", "none"]))
  runs.csharp.push(run(csharp, [file, "--time", "Binaural"]))
}
const [ours, theirs] = [runs.blood, runs.csharp].map((all) => [0, 1].map((i) => median(all.map((one) => one[i]))))

const digits = (x) => x.toFixed(x < 10 ? 1 : 0)
const rows = [
  { name: "Render speed", unit: "× real time", better: "faster", by: ours[0] / theirs[0] },
  { name: "Time to decode", unit: " ms", note: `metadata and all samples, ${Math.round(fs.statSync(file).size / 1e6)} MB`, better: "faster", by: theirs[1] / ours[1] }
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
    return text(LEFT, y + 12, 13, "#f4ede4", row.name) + (row.note ? text(LEFT + 126, y + 12, 12, "#8a827b", row.note) : "")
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
