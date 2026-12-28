// The audio thread: plays the blocks the worker sends, in their order, and tells what it plays. A change makes the worker send
// new versions of blocks that are still to be played.
/** With fewer blocks than this left, the page is told to leave the worker more time. */
const LOW = 2
/** Samples over which a version gives way to another that came too late to follow on from it. */
const FADE = 256

class Speaker extends AudioWorkletProcessor {
  constructor() {
    super()
    this.start(-1)
    this.port.onmessage = ({ data }) => {
      this.worker = data
      this.worker.onmessage = ({ data }) => data.block ? this.take(data) : this.start(data.turn)
    }
  }

  start(turn) {
    this.turn = turn
    /** The block that plays and those after it, the number of the first, how much of it was played, and its version. */
    this.blocks = []
    this.index = this.at = 0
    this.version = 0
    /** What the block that plays is faded in from. */
    this.from = null
    this.waiting = true
    this.low = false
  }

  take(block) {
    const place = block.index - this.index
    if (block.turn !== this.turn || place < 0 || (place === 0 && this.at > 0)) return
    block.older = this.blocks[place]
    this.blocks[place] = block
  }

  begin(block, when) {
    this.from = null
    if (block.index > 0 && block.after !== this.version) {
      this.from = block.older
      while (this.from && this.from.after !== this.version) this.from = this.from.older
    }
    this.version = block.version
    this.worker.postMessage({ turn: this.turn, begun: block.index })
    this.port.postMessage({ turn: this.turn, at: block.at, levels: block.levels, when })
  }

  process(_, [output]) {
    const channels = output.length, size = output[0].length
    let done = 0
    // It starts, and goes on where the worker was too late, with all that is to be kept ready
    const newest = this.blocks.at(-1)
    if (newest && (newest.last || this.blocks.length >= newest.ready)) this.waiting = false
    while (done < size && !this.waiting && this.blocks.length) {
      if (this.at === 0) this.begin(this.blocks[0], (currentFrame + done) / sampleRate)
      const { block, at, frames, last } = this.blocks[0]
      const length = block.length / channels
      const count = Math.min(size - done, length - this.at)
      for (let c = 0; c < channels; c++) {
        const to = output[c]
        for (let i = 0; i < count; i++) to[done + i] = block[(this.at + i) * channels + c]
        for (let i = this.at; this.from && i < Math.min(this.at + count, FADE); i++) {
          to[done + i - this.at] += (this.from.block[i * channels + c] - to[done + i - this.at]) * (1 - (i + 1) / FADE)
        }
      }
      done += count
      this.at += count
      if (this.at === length) {
        this.blocks.shift()
        this.at = 0
        this.index++
        if (last) {
          this.port.postMessage({ turn: this.turn, ended: at + frames })
          this.waiting = true
        }
      }
    }
    const low = !this.waiting && this.blocks.length < LOW && !this.blocks.at(-1)?.last
    if (low && !this.low) this.port.postMessage({ turn: this.turn, low })
    this.low = low
    if (done < size && !this.waiting) {
      this.waiting = true
      this.worker.postMessage({ turn: this.turn })
    }
    return true
  }
}

registerProcessor("speaker", Speaker)
