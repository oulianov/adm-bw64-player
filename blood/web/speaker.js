// The audio thread: plays the blocks the worker sends, in their order, and tells what it plays.
/** With fewer blocks than this left, the worker is told to keep more, and the page to leave it more time. */
const LOW = 2

class Speaker extends AudioWorkletProcessor {
  constructor() {
    super()
    this.blocks = []
    this.at = 0
    this.turn = -1
    this.played = 0
    this.waiting = true
    this.low = false
    this.port.onmessage = ({ data }) => {
      this.worker = data
      this.worker.onmessage = ({ data }) => {
        if (data.block) {
          if (data.turn === this.turn) this.blocks.push(data)
        } else {
          this.turn = data.turn
          this.blocks = []
          this.at = this.played = 0
          this.waiting = true
          this.low = false
        }
      }
    }
  }

  process(_, [output]) {
    const channels = output.length, size = output[0].length
    let done = 0
    // It starts, and goes on where the worker was too late, with all that is to be kept ready
    const newest = this.blocks.at(-1)
    if (newest && (newest.last || this.blocks.length >= newest.ready)) this.waiting = false
    while (done < size && !this.waiting && this.blocks.length) {
      const { block, at, frames, levels, last } = this.blocks[0]
      if (this.at === 0) this.port.postMessage({ turn: this.turn, at, levels, when: (currentFrame + done) / sampleRate })
      const length = block.length / channels
      const count = Math.min(size - done, length - this.at)
      for (let c = 0; c < channels; c++) {
        const to = output[c]
        for (let i = 0; i < count; i++) to[done + i] = block[(this.at + i) * channels + c]
      }
      done += count
      this.at += count
      if (this.at === length) {
        this.blocks.shift()
        this.at = 0
        this.played += length
        this.worker.postMessage({ turn: this.turn, played: this.played, left: this.blocks.length })
        if (last) {
          this.port.postMessage({ turn: this.turn, ended: at + frames })
          this.waiting = true
        }
      }
    }
    const low = !this.waiting && this.blocks.length < LOW && !this.blocks.at(-1)?.last
    if (low && !this.low) {
      this.worker.postMessage({ turn: this.turn, played: this.played, left: this.blocks.length, low })
      this.port.postMessage({ turn: this.turn, low })
    }
    this.low = low
    if (done < size) this.waiting = true
    return true
  }
}

registerProcessor("speaker", Speaker)
