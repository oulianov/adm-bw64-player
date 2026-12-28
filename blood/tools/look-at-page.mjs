// Opens the built page in a silent browser and takes pictures of it:
//   PLAYWRIGHT=path/to/playwright/index.mjs node tools/look-at-page.mjs site out.png [step...]
// REDUCED_MOTION=1 asks for less motion. BROWSER=firefox or webkit takes another browser. WebKit cannot be silenced: do not play in it.
// The sound it plays can be written to a file, and what it exports too.
// Steps: record, sound:FILE.f32, save:X,Y,FILE, play, wait:SECONDS, click:X,Y, down:X,Y, move:X,Y, up, wheel:DY, key:NAME, size:W,H, shot:FILE, open:FILE, state
import { createServer } from "node:http"
import { readFile, writeFile } from "node:fs/promises"
import { extname, join, normalize } from "node:path"

const browsers = await import(process.env.PLAYWRIGHT ?? "playwright")
const name = process.env.BROWSER ?? "chromium"
const [site, out, ...steps] = process.argv.slice(2)
const types = { ".html": "text/html", ".js": "text/javascript", ".wasm": "application/wasm" }
const server = createServer(async (request, response) => {
  const path = normalize(decodeURIComponent(new URL(request.url, "http://x").pathname))
  try {
    const body = await readFile(join(site, path === "/" ? "index.html" : path))
    response.writeHead(200, { "Content-Type": types[extname(path)] ?? (path === "/" ? "text/html" : "application/octet-stream") }).end(body)
  } catch {
    response.writeHead(404).end()
  }
}).listen(0, "127.0.0.1")
await new Promise((done) => server.once("listening", done))

const browser = await browsers[name].launch({
  chromium: { channel: "chromium", args: ["--mute-audio", "--enable-gpu", "--use-angle=metal", "--enable-unsafe-webgpu"] },
  firefox: { firefoxUserPrefs: { "media.volume_scale": "0.0", "media.autoplay.default": 0 } },
  webkit: {}
}[name])
const page = await browser.newPage({ viewport: { width: 1440, height: 900 }, deviceScaleFactor: 2, reducedMotion: process.env.REDUCED_MOTION ? "reduce" : null })
page.on("console", (message) => { if (message.type() !== "log" || message.text().startsWith("probe")) console.log(`[${message.type()}]`, message.text().slice(0, 1500)) })
page.on("pageerror", (error) => console.log("[page error]", error.stack ?? error.message))
if (steps.includes("record")) await page.addInitScript(() => {
  // Taps what goes to the device
  const recorder = `registerProcessor("tap", class extends AudioWorkletProcessor {
    process([input]) { if (input.length) this.port.postMessage(input.map((channel) => channel.slice())); return true }
  })`
  const module = URL.createObjectURL(new Blob([recorder], { type: "text/javascript" }))
  const add = AudioWorklet.prototype.addModule
  AudioWorklet.prototype.addModule = async function (url) { await add.call(this, module); return add.call(this, url) }
  const Node = AudioWorkletNode
  window.recorded = []
  window.AudioWorkletNode = class extends Node {
    constructor(context, name, options) {
      super(context, name, options)
      const tap = new Node(context, "tap", { numberOfOutputs: 0, channelCount: options.outputChannelCount[0], channelCountMode: "explicit", channelInterpretation: "discrete" })
      this.connect(tap)
      tap.port.onmessage = ({ data }) => recorded.push(data)
    }
  }
})
// A size given first is the one the page starts with
if (steps[0]?.startsWith("size:")) {
  const [width, height] = steps.shift().slice(5).split(",").map(Number)
  await page.setViewportSize({ width, height })
}
await page.goto(`http://127.0.0.1:${server.address().port}/`)
await page.waitForTimeout(1500)
for (const step of steps) {
  const [action, value = ""] = step.split(/:(.*)/s)
  const numbers = value.split(",").map(Number)
  if (action === "play") await page.keyboard.press("Space")
  if (action === "wait") await page.waitForTimeout(numbers[0] * 1000)
  if (action === "click") await page.mouse.click(...numbers)
  if (action === "down") { await page.mouse.move(...numbers); await page.mouse.down() }
  if (action === "move") await page.mouse.move(...numbers, { steps: 8 })
  if (action === "up") await page.mouse.up()
  if (action === "sound") {
    const text = await page.evaluate(() => {
      const channels = recorded[0].length, size = recorded[0][0].length
      const all = new Float32Array(recorded.length * size * channels)
      recorded.forEach((part, k) => part.forEach((channel, c) => channel.forEach((x, i) => { all[(k * size + i) * channels + c] = x })))
      const bytes = new Uint8Array(all.buffer)
      let text = ""
      for (let i = 0; i < bytes.length; i += 32768) text += String.fromCharCode(...bytes.subarray(i, i + 32768))
      return btoa(text)
    })
    await writeFile(value, Buffer.from(text, "base64"))
  }
  if (action === "save") {
    const [x, y, file] = value.split(",")
    const from = performance.now()
    const [download] = await Promise.all([page.waitForEvent("download", { timeout: 100_000 }), page.mouse.click(Number(x), Number(y))])
    await download.saveAs(file)
    console.log(`saved ${download.suggestedFilename()} in ${((performance.now() - from) / 1000).toFixed(1)} s`)
  }
  if (action === "wheel") await page.mouse.wheel(0, numbers[0])
  if (action === "key") await page.keyboard.press(value)
  if (action === "size") await page.setViewportSize({ width: numbers[0], height: numbers[1] })
  if (action === "open") await page.setInputFiles("#picker", value)
  if (action === "shot") await page.screenshot({ path: value })
  if (action === "frames") console.log("frames a second:", await page.evaluate(() => new Promise((done) => {
    let count = 0
    const from = performance.now()
    const tick = (now) => (count++, now - from > 3000 ? done((count * 1000 / (now - from)).toFixed(1)) : requestAnimationFrame(tick))
    requestAnimationFrame(tick)
  })))
  if (action === "state") console.log(await page.locator("#access button").evaluateAll((all) => all.map((one) => `${one.getAttribute("aria-label")}${one.getAttribute("aria-valuenow") ? ` ${one.getAttribute("aria-valuenow")}` : ""}`).join(" | ")))
}
await page.screenshot({ path: out })
await browser.close()
server.close()
