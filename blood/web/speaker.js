// The audio thread: plays the blocks the worker sends, in their order, and tells what it plays.
/** Blocks to have before the sound starts, and before it goes on where the worker was too late. */
const START = 3

class Speaker extends AudioWorkletProcessor {
  constructor() {
    super()
    this.blocks = []
    this.at = 0
    this.turn = -1
    this.played = 0
    this.waiting = true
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
        }
      }
    }
  }

  process(_, [output]) {
    const channels = output.length, size = output[0].length
    let done = 0
    if (this.blocks.length >= START || this.blocks.at(-1)?.last) this.waiting = false
    while (done < size && !this.waiting && this.blocks.length) {
      const { block, at, frames, levels, last } = this.blocks[0]
      if (this.at === 0) this.port.postMessage({ at, levels })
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
        this.worker.postMessage({ turn: this.turn, played: this.played })
        if (last) {
          this.port.postMessage({ ended: at + frames })
          this.waiting = true
        }
      }
    }
    // The worker was too late for what comes after the block before
    if (done < size && !this.waiting) {
      this.waiting = true
      this.worker.postMessage({ turn: this.turn, played: this.played, late: true })
    }
    return true
  }
}

registerProcessor("speaker", Speaker)
