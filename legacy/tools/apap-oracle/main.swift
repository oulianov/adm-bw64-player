// Build and run (from admbw64-player/): swiftc -O legacy/tools/apap-oracle/main.swift -o build/apap-oracle && build/apap-oracle local/apap local/apap/oracle
//
// Measurement oracle for AUSpatialMixer (aumx/3dem/appl) driven offline through the public Audio Unit API.
// Arguments: <dir holding logic/ and Presets/ .aupreset files> <output dir> [--only <preset key>] [--serial] [--probe]
//   --probe           print the unit facts (latency, parameters, properties read back) for four ways of loading the first preset as JSON, render nothing
//   --only            one of logic-general, logic-movie, system-general
//   --serial          render the scenarios one after the other instead of on all cores
//   --direction-grid  write <output dir>/<key>/direction-grid.f32: the direct sound of one object on a 5 degree grid
//   --experiment      print a few one-off renders (load wait, source modes, labels); --keep also stores them as WAV
// The unit loads its room filters on another thread after Initialize: every render waits 0.3 s first (see Scenario).
// Offline only: the unit is pulled with AudioUnitRender, no output device is opened.
import AudioToolbox
import Accelerate
import Foundation

let fs = 48000.0
let blockSize = 512
let kScopeGlobal: AudioUnitScope = kAudioUnitScope_Global
let kScopeInput: AudioUnitScope = kAudioUnitScope_Input
let kScopeOutput: AudioUnitScope = kAudioUnitScope_Output

// Parameter ids (input scope): public names from AudioUnitParameters.h where they exist.
let pAzimuth: AudioUnitParameterID = 0, pElevation: AudioUnitParameterID = 1, pDistance: AudioUnitParameterID = 2
let pGain: AudioUnitParameterID = 3, pReverbBlend: AudioUnitParameterID = 8, pPostProcBlend: AudioUnitParameterID = 35

// MARK: - small helpers

func setProp<T>(_ u: AudioUnit, _ id: AudioUnitPropertyID, _ scope: AudioUnitScope, _ el: AudioUnitElement, _ v: T) -> OSStatus {
    var x = v
    return withUnsafePointer(to: &x) { AudioUnitSetProperty(u, id, scope, el, $0, UInt32(MemoryLayout<T>.size)) }
}

func getProp<T>(_ u: AudioUnit, _ id: AudioUnitPropertyID, _ scope: AudioUnitScope, _ el: AudioUnitElement, _ initial: T) -> (OSStatus, T) {
    var x = initial
    var size = UInt32(MemoryLayout<T>.size)
    let st = withUnsafeMutablePointer(to: &x) { AudioUnitGetProperty(u, id, scope, el, $0, &size) }
    return (st, x)
}

func db10(_ x: Double) -> Double { x > 1e-30 ? 10 * log10(x) : -300 }
func db20(_ x: Double) -> Double { x > 1e-15 ? 20 * log10(x) : -300 }
func r(_ x: Double, _ digits: Int = 3) -> Double {
    if !x.isFinite { return -300 }
    let m = pow(10.0, Double(digits)); return (x * m).rounded() / m
}
/// Round to significant digits (for energies spanning many decades).
func sig(_ x: Double, _ digits: Int = 6) -> Double {
    if x == 0 || !x.isFinite { return 0 }
    let m = pow(10.0, Double(digits) - ceil(log10(abs(x)))); return (x * m).rounded() / m
}

struct Rng {  // splitmix64, fixed seeds
    var s: UInt64
    mutating func next() -> UInt64 {
        s &+= 0x9E3779B97F4A7C15
        var z = s
        z = (z ^ (z >> 30)) &* 0xBF58476D1CE4E5B9
        z = (z ^ (z >> 27)) &* 0x94D049BB133111EB
        return z ^ (z >> 31)
    }
    mutating func uniform() -> Double { Double(next() >> 11) / Double(1 << 53) * 2 - 1 }
}

/// White noise, uniform distribution, scaled to the requested RMS.
func whiteNoise(seed: UInt64, frames: Int, rms: Double) -> [Float] {
    var g = Rng(s: seed)
    let a = rms * 3.0.squareRoot()
    return (0..<frames).map { _ in Float(g.uniform() * a) }
}

func tone(freq: Double, frames: Int, amp: Double) -> [Float] {
    (0..<frames).map { Float(amp * sin(2 * Double.pi * freq * Double($0) / fs)) }
}

func writeWav(_ path: String, _ l: [Float], _ rr: [Float], frames: Int) {
    var d = Data()
    func u32(_ v: UInt32) { var x = v.littleEndian; d.append(Data(bytes: &x, count: 4)) }
    func u16(_ v: UInt16) { var x = v.littleEndian; d.append(Data(bytes: &x, count: 2)) }
    let dataBytes = UInt32(frames * 8)
    d.append("RIFF".data(using: .ascii)!); u32(36 + dataBytes); d.append("WAVE".data(using: .ascii)!)
    d.append("fmt ".data(using: .ascii)!); u32(16); u16(3); u16(2); u32(UInt32(fs)); u32(UInt32(fs) * 8); u16(8); u16(32)
    d.append("data".data(using: .ascii)!); u32(dataBytes)
    var inter = [Float](repeating: 0, count: frames * 2)
    for i in 0..<frames { inter[2 * i] = l[i]; inter[2 * i + 1] = rr[i] }
    inter.withUnsafeBufferPointer { d.append(UnsafeBufferPointer(start: UnsafeRawPointer($0.baseAddress!).assumingMemoryBound(to: UInt8.self), count: frames * 8)) }
    FileManager.default.createFile(atPath: path, contents: d)
}

// MARK: - analysis

let bands: [(String, Double, Double)] = [
    ("30-100", 30, 100), ("120-250", 120, 250), ("300-2000", 300, 2000), ("2000-8000", 2000, 8000),
]

func log(_ s: String) { FileHandle.standardError.write((s + "\n").data(using: .utf8)!) }

/// One-sided power spectrum, scaled so that the sum over bins equals the time-domain energy. Returns (power, bin width Hz).
func powerSpectrum(_ x: [Float]) -> ([Double], Double) {
    var n = 1; var log2n: vDSP_Length = 0
    while n < x.count { n <<= 1; log2n += 1 }
    var re = [Float](repeating: 0, count: n / 2), im = [Float](repeating: 0, count: n / 2)
    var padded = x + [Float](repeating: 0, count: n - x.count)
    let setup = vDSP_create_fftsetup(log2n, FFTRadix(kFFTRadix2))!
    defer { vDSP_destroy_fftsetup(setup) }
    var out = [Double](repeating: 0, count: n / 2 + 1)
    re.withUnsafeMutableBufferPointer { rp in
        im.withUnsafeMutableBufferPointer { ip in
            var split = DSPSplitComplex(realp: rp.baseAddress!, imagp: ip.baseAddress!)
            padded.withUnsafeMutableBufferPointer { pp in
                pp.baseAddress!.withMemoryRebound(to: DSPComplex.self, capacity: n / 2) { vDSP_ctoz($0, 2, &split, 1, vDSP_Length(n / 2)) }
            }
            vDSP_fft_zrip(setup, &split, 1, log2n, FFTDirection(FFT_FORWARD))
            // vDSP packs: re[0] = DC, im[0] = Nyquist; values are 2x the mathematical DFT.
            let scale = 1.0 / (4.0 * Double(n))
            out[0] = Double(rp[0]) * Double(rp[0]) * scale
            out[n / 2] = Double(ip[0]) * Double(ip[0]) * scale
            for k in 1..<(n / 2) { out[k] = 2 * (Double(rp[k]) * Double(rp[k]) + Double(ip[k]) * Double(ip[k])) * scale }
        }
    }
    return (out, fs / Double(n))
}

func bandEnergies(_ p: [Double], _ df: Double) -> [Double] {
    bands.map { b in
        var s = 0.0
        let k0 = Int((b.1 / df).rounded(.up)), k1 = min(p.count - 1, Int((b.2 / df).rounded(.up)) - 1)
        if k1 >= k0 { for k in k0...k1 { s += p[k] } }
        return s
    }
}

func onset(_ x: [Float]) -> Int {
    var pk: Float = 0
    for v in x { pk = max(pk, abs(v)) }
    if pk == 0 { return -1 }
    let th = 0.1 * pk
    return x.firstIndex { abs($0) > th } ?? -1
}

/// Samples (from index 0) at which the Schroeder backward-integrated energy has fallen by each amount.
func decayTimes(_ e: [Double], _ drops: [Double]) -> [Int] {
    let total = e.reduce(0, +)
    if total <= 0 { return drops.map { _ in -1 } }
    var res = drops.map { _ in e.count }
    var remaining = total
    var di = 0
    for i in 0..<e.count {
        while di < drops.count && remaining <= total * pow(10, -drops[di] / 10) { res[di] = i; di += 1 }
        if di >= drops.count { break }
        remaining -= e[i]
    }
    return res
}

/// Lag (in samples, right relative to left; positive = right ear later) maximising the cross-correlation of the first few ms.
func xcorrLag(_ l: [Float], _ rr: [Float], maxLag: Int = 60) -> Int {
    let ol = onset(l), or = onset(rr)
    if ol < 0 || or < 0 { return 0 }
    let start = max(0, min(ol, or) - 16), len = min(384, l.count - start - maxLag - 1)
    if len <= 0 { return 0 }
    var best = -Double.infinity, bestLag = 0
    for lag in -maxLag...maxLag {
        var s = 0.0
        for i in 0..<len {
            let j = start + i + lag
            if j >= 0 && j < rr.count { s += Double(l[start + i]) * Double(rr[j]) }
        }
        if s > best { best = s; bestLag = lag }
    }
    return bestLag
}

func analyze(_ l: [Float], _ rr: [Float], inputRms: Double? = nil) -> [String: Any] {
    let (pl, df) = powerSpectrum(l), (pr, _) = powerSpectrum(rr)
    let bl = bandEnergies(pl, df), br = bandEnergies(pr, df)
    var el = 0.0, er = 0.0, peakL = 0.0, peakR = 0.0
    var e = [Double](repeating: 0, count: l.count)
    for i in 0..<l.count {
        let a = Double(l[i]), b = Double(rr[i])
        el += a * a; er += b * b; peakL = max(peakL, abs(a)); peakR = max(peakR, abs(b)); e[i] = a * a + b * b
    }
    let ol = onset(l), or = onset(rr)
    let dt = decayTimes(e, [10, 30, 60])
    let firstOn = [ol, or].filter { $0 >= 0 }.min() ?? 0
    var bandObj: [String: Any] = [:]
    for (i, b) in bands.enumerated() {
        // gain_db: mean power gain over the band for a unit impulse input (a unit impulse has 2*bandwidth/fs energy in a band).
        let ref = 2 * (b.2 - b.1) / fs
        bandObj[b.0] = [
            "left": sig(bl[i]), "right": sig(br[i]), "sum": sig(bl[i] + br[i]),
            "left_db_re_flat": r(db10(bl[i] / ref), 2), "right_db_re_flat": r(db10(br[i] / ref), 2),
        ] as [String: Any]
    }
    var out: [String: Any] = [
        "band_energy": bandObj,
        "band_note": "energy = sum of squared samples falling in the band; *_db_re_flat = 10log10(energy / energy of a unit impulse in that band), i.e. mean power gain when the input is a unit impulse",
        "energy_left": sig(el), "energy_right": sig(er), "energy_total": sig(el + er), "energy_total_db": r(db10(el + er), 2),
        "peak_left": sig(peakL), "peak_right": sig(peakR), "peak": sig(max(peakL, peakR)),
        "onset_left": ol, "onset_right": or, "onset_ms": r(Double(firstOn) / fs * 1000, 3),
        "onset_note": "first sample whose magnitude exceeds 10% of that ear's peak; sample index from the start of the render (input impulse at sample 0)",
        "itd_onset_samples_right_minus_left": (ol >= 0 && or >= 0) ? or - ol : 0,
        "itd_xcorr_samples_right_minus_left": xcorrLag(l, rr),
        "ild_db_left_minus_right": r(db10(el) - db10(er), 2),
        "decay_samples_from_start": ["-10dB": dt[0], "-30dB": dt[1], "-60dB": dt[2]],
        "decay_ms_from_onset": ["-10dB": r(Double(dt[0] - firstOn) / fs * 1000, 2), "-30dB": r(Double(dt[1] - firstOn) / fs * 1000, 2), "-60dB": r(Double(dt[2] - firstOn) / fs * 1000, 2)],
    ]
    if let ir = inputRms {
        let n = Double(l.count)
        out["rms_left_db"] = r(db10(el / n), 2); out["rms_right_db"] = r(db10(er / n), 2)
        out["input_rms_db"] = r(db20(ir), 2)
        out["gain_left_db"] = r(db10(el / n) - db20(ir), 2); out["gain_right_db"] = r(db10(er / n) - db20(ir), 2)
        out["gain_sum_db"] = r(db10((el + er) / n) - db20(ir), 2)
    }
    return out
}

/// Frequency (Hz) where the magnitude falls 3 dB below its 20-40 Hz mean; plus the slope. For the LFE lowpass.
func lowpassFacts(_ x: [Float]) -> [String: Any] {
    let (p, df) = powerSpectrum(x)
    func mean(_ lo: Double, _ hi: Double) -> Double {
        let k0 = Int(lo / df), k1 = Int(hi / df); var s = 0.0
        for k in k0...k1 { s += p[k] }
        return s / Double(k1 - k0 + 1)
    }
    let ref = mean(20, 40)
    if ref <= 0 { return ["silent": true] }
    var f3 = -1.0
    for k in Int(40 / df)..<p.count where p[k] < ref / 2 { // -3.01 dB
        let a = db10(p[k - 1] / ref), b = db10(p[k] / ref)
        f3 = (Double(k - 1) + (-3.0103 - a) / (b - a)) * df; break
    }
    func at(_ f: Double) -> Double { r(db10(mean(f * 0.97, f * 1.03) / ref), 2) }
    return ["minus3dB_hz": r(f3, 1), "passband_ref": "mean power 20-40 Hz",
            "db_re_passband": ["60": at(60), "100": at(100), "150": at(150), "300": at(300), "600": at(600), "1200": at(1200), "2400": at(2400)]]
}

/// Power gain (dB) of a response around a frequency (within +-8%), for a unit impulse input.
func gainAt(_ x: [Float], _ f: Double) -> Double {
    let (p, df) = powerSpectrum(x)
    let k0 = Int(f * 0.92 / df), k1 = Int(f * 1.08 / df); var s = 0.0
    for k in k0...k1 { s += p[k] }
    // mean |H|^2 = mean one-sided power * N / 2 = mean power * fs / (2 df)
    return db10(s / Double(k1 - k0 + 1) * fs / (2 * df))
}

/// Least squares y ~ a*d + c*q over both ears. Returns (a, c, residual energy / energy of y).
func fit2(_ y: ([Float], [Float]), _ d: ([Float], [Float]), _ q: ([Float], [Float])) -> (Double, Double, Double) {
    var dd = 0.0, qq = 0.0, dq = 0.0, yd = 0.0, yq = 0.0, yy = 0.0
    for (ya, da, qa) in [(y.0, d.0, q.0), (y.1, d.1, q.1)] {
        let n = min(ya.count, da.count, qa.count)
        for i in 0..<n {
            let Y = Double(ya[i]), D = Double(da[i]), Q = Double(qa[i])
            dd += D * D; qq += Q * Q; dq += D * Q; yd += Y * D; yq += Y * Q; yy += Y * Y
        }
    }
    let det = dd * qq - dq * dq
    if abs(det) < 1e-30 || yy == 0 { return (dd > 0 ? yd / dd : 0, 0, 1) }
    let a = (yd * qq - yq * dq) / det, c = (yq * dd - yd * dq) / det
    let res = yy - 2 * a * yd - 2 * c * yq + a * a * dd + c * c * qq + 2 * a * c * dq
    return (a, c, max(0, res) / yy)
}

func energy(_ x: ([Float], [Float])) -> Double {
    var s = 0.0
    for v in x.0 { s += Double(v) * Double(v) }
    for v in x.1 { s += Double(v) * Double(v) }
    return s
}

// MARK: - unit driver

final class InputCtx {
    var channels: [[Float]]
    init(_ c: [[Float]]) { channels = c }
}

let renderCallback: AURenderCallback = { refCon, _, ts, _, nFrames, ioData in
    let ctx = Unmanaged<InputCtx>.fromOpaque(refCon).takeUnretainedValue()
    let start = Int(ts.pointee.mSampleTime)
    let abl = UnsafeMutableAudioBufferListPointer(ioData!)
    for (c, buf) in abl.enumerated() {
        let dst = buf.mData!.assumingMemoryBound(to: Float.self)
        let n = Int(nFrames)
        if c < ctx.channels.count {
            let src = ctx.channels[c]
            for i in 0..<n { let j = start + i; dst[i] = (j >= 0 && j < src.count) ? src[j] : 0 }
        } else {
            for i in 0..<n { dst[i] = 0 }
        }
    }
    return noErr
}

struct ObjectSpec {
    var azimuth: Float = 0, elevation: Float = 0, distance: Float = 1
    var params: [AudioUnitParameterID: Float] = [:]   // extra input-scope parameters set after Initialize
    var signal: [Float] = []
    var sourceMode: UInt32 = 2                        // 3005: 2 = point source
    var channelLabel: AudioChannelLabel? = nil        // when set, the mono input gets a one-channel layout with this label
    var props: [(AudioUnitPropertyID, UInt32)] = []   // extra input-scope UInt32 properties set before Initialize
}

struct Automation { var frame: Int; var element: AudioUnitElement; var param: AudioUnitParameterID; var value: Float }

enum PresetMode: String { case logicSequence, classInfoOnly, factoryOnly, none }

struct Scenario {
    var name: String
    var group: String
    var bedTag: AudioChannelLayoutTag = kAudioChannelLayoutTag_Atmos_7_1_4
    var bedSignals: [[Float]] = []             // per bed channel; missing channels are silent
    var bedParams: [AudioUnitParameterID: Float] = [:]
    var objects: [ObjectSpec] = []
    var frames: Int = 48000
    var automation: [Automation] = []          // applied at the first block boundary at or after `frame`
    var presetMode: PresetMode = .logicSequence
    var factoryPreset: Int32 = 1
    var globalProps: [(AudioUnitPropertyID, UInt32)] = []   // extra global UInt32 properties set before Initialize
    var bedProps: [(AudioUnitPropertyID, UInt32)] = []      // extra UInt32 properties on the bed input, set before Initialize
    var globalParams: [AudioUnitParameterID: Float] = [:]   // global-scope parameters set after Initialize
    /// Seconds to wait between Initialize and the first render. The unit loads its room filters on another thread:
    /// a render that starts at once has the direct sound only (measured: 0.05 s is enough, 0 is not).
    var sleepAfterInit: Double = 0.3
    var storeWav = true
    var truncate = true
    var inputRms: Double? = nil
    var meta: [String: Any] = [:]
}

func channelCount(_ tag: AudioChannelLayoutTag) -> Int { Int(tag & 0xFFFF) }

struct Step { var name: String; var status: OSStatus }

final class Unit {
    let au: AudioUnit
    var steps: [Step] = []
    var ctxs: [InputCtx] = []
    init?() {
        var desc = AudioComponentDescription(componentType: kAudioUnitType_Mixer, componentSubType: kAudioUnitSubType_SpatialMixer,
                                             componentManufacturer: kAudioUnitManufacturer_Apple, componentFlags: 0, componentFlagsMask: 0)
        guard let comp = AudioComponentFindNext(nil, &desc) else { return nil }
        var u: AudioUnit?
        let st = AudioComponentInstanceNew(comp, &u)
        guard st == noErr, let uu = u else { return nil }
        au = uu
    }
    deinit { AudioUnitUninitialize(au); AudioComponentInstanceDispose(au) }
    @discardableResult func step(_ name: String, _ st: OSStatus) -> OSStatus { steps.append(Step(name: name, status: st)); return st }

    static func format(_ channels: Int) -> AudioStreamBasicDescription {
        AudioStreamBasicDescription(mSampleRate: fs, mFormatID: kAudioFormatLinearPCM,
                                    mFormatFlags: kAudioFormatFlagIsFloat | kAudioFormatFlagIsPacked | kAudioFormatFlagIsNonInterleaved,
                                    mBytesPerPacket: 4, mFramesPerPacket: 1, mBytesPerFrame: 4, mChannelsPerFrame: UInt32(channels), mBitsPerChannel: 32, mReserved: 0)
    }

    func setLayout(_ scope: AudioUnitScope, _ el: AudioUnitElement, _ tag: AudioChannelLayoutTag) -> OSStatus {
        var layout = AudioChannelLayout()
        layout.mChannelLayoutTag = tag
        return AudioUnitSetProperty(au, kAudioUnitProperty_AudioChannelLayout, scope, el, &layout, UInt32(MemoryLayout<AudioChannelLayout>.size))
    }

    /// The configuration sequence. Mirrors what Logic's Apap renderer does, as far as the public API allows.
    func configure(preset: NSDictionary?, mode: PresetMode, factoryPreset: Int32 = 1, bedTag: AudioChannelLayoutTag, objects: [ObjectSpec], globalProps: [(AudioUnitPropertyID, UInt32)], bedProps: [(AudioUnitPropertyID, UInt32)] = []) {
        let objectCount = objects.count
        step("set 3100 output type = 1 (headphones)", setProp(au, kAudioUnitProperty_SpatialMixerOutputType, kScopeGlobal, 0, UInt32(1)))
        step("set element count (input) = \(1 + objectCount)", setProp(au, kAudioUnitProperty_ElementCount, kScopeInput, 0, UInt32(1 + objectCount)))
        step("set output stream format (48 kHz, 2 ch float non-interleaved)", setProp(au, kAudioUnitProperty_StreamFormat, kScopeOutput, 0, Unit.format(2)))
        step("set output channel layout = Stereo", setLayout(kScopeOutput, 0, kAudioChannelLayoutTag_Stereo))
        step("set bed input stream format (\(channelCount(bedTag)) ch)", setProp(au, kAudioUnitProperty_StreamFormat, kScopeInput, 0, Unit.format(channelCount(bedTag))))
        step("set bed input channel layout tag \(bedTag >> 16)<<16|\(bedTag & 0xFFFF)", setLayout(kScopeInput, 0, bedTag))
        for i in 0..<objectCount {
            let el = AudioUnitElement(1 + i)
            step("set object \(el) stream format (mono)", setProp(au, kAudioUnitProperty_StreamFormat, kScopeInput, el, Unit.format(1)))
        }
        if mode == .logicSequence || mode == .factoryOnly {
            var p = AUPreset(presetNumber: factoryPreset, presetName: nil)
            step("set PresentPreset factory number \(factoryPreset)", AudioUnitSetProperty(au, kAudioUnitProperty_PresentPreset, kScopeGlobal, 0, &p, UInt32(MemoryLayout<AUPreset>.size)))
        }
        if let preset = preset, mode == .logicSequence || mode == .classInfoOnly {
            var plist: CFPropertyList? = preset
            step("set ClassInfo (preset property list)", AudioUnitSetProperty(au, kAudioUnitProperty_ClassInfo, kScopeGlobal, 0, &plist, UInt32(MemoryLayout<CFPropertyList?>.size)))
        }
        // After the preset: the preset state may carry another element count or other formats, so apply the routing again.
        step("set element count (input) again", setProp(au, kAudioUnitProperty_ElementCount, kScopeInput, 0, UInt32(1 + objectCount)))
        step("set bed input stream format again", setProp(au, kAudioUnitProperty_StreamFormat, kScopeInput, 0, Unit.format(channelCount(bedTag))))
        step("set bed input channel layout again", setLayout(kScopeInput, 0, bedTag))
        step("bed: set 3000 algorithm = 7 (UseOutputType)", setProp(au, kAudioUnitProperty_SpatializationAlgorithm, kScopeInput, 0, UInt32(7)))
        step("bed: set 3005 source mode = 3 (AmbienceBed)", setProp(au, kAudioUnitProperty_SpatialMixerSourceMode, kScopeInput, 0, UInt32(3)))
        for i in 0..<objectCount {
            let el = AudioUnitElement(1 + i)
            step("object \(el): set stream format (mono) again", setProp(au, kAudioUnitProperty_StreamFormat, kScopeInput, el, Unit.format(1)))
            step("object \(el): set 3000 algorithm = 7", setProp(au, kAudioUnitProperty_SpatializationAlgorithm, kScopeInput, el, UInt32(7)))
            step("object \(el): set 3005 source mode = \(objects[i].sourceMode)", setProp(au, kAudioUnitProperty_SpatialMixerSourceMode, kScopeInput, el, objects[i].sourceMode))
            if let label = objects[i].channelLabel {
                var layout = AudioChannelLayout()
                layout.mChannelLayoutTag = kAudioChannelLayoutTag_UseChannelDescriptions
                layout.mNumberChannelDescriptions = 1
                layout.mChannelDescriptions.mChannelLabel = label
                step("object \(el): set one-channel layout with label \(label)", AudioUnitSetProperty(au, kAudioUnitProperty_AudioChannelLayout, kScopeInput, el, &layout, UInt32(MemoryLayout<AudioChannelLayout>.size)))
            }
            for (id, v) in objects[i].props { step("object \(el): set property \(id) = \(v)", setProp(au, id, kScopeInput, el, v)) }
        }
        for (id, v) in bedProps { step("bed: set property \(id) = \(v)", setProp(au, id, kScopeInput, 0, v)) }
        for (id, v) in globalProps { step("set global property \(id) = \(v)", setProp(au, id, kScopeGlobal, 0, v)) }
        step("set MaximumFramesPerSlice = \(blockSize)", setProp(au, kAudioUnitProperty_MaximumFramesPerSlice, kScopeGlobal, 0, UInt32(blockSize)))
    }

    func installCallback(_ el: AudioUnitElement, _ channels: [[Float]]) {
        let ctx = InputCtx(channels)
        ctxs.append(ctx)
        let cb = AURenderCallbackStruct(inputProc: renderCallback, inputProcRefCon: Unmanaged.passUnretained(ctx).toOpaque())
        step("set render callback on input \(el)", setProp(au, kAudioUnitProperty_SetRenderCallback, kScopeInput, el, cb))
    }

    func setParam(_ id: AudioUnitParameterID, _ scope: AudioUnitScope, _ el: AudioUnitElement, _ v: Float, log: Bool = true) {
        let st = AudioUnitSetParameter(au, id, scope, el, v, 0)
        if log || st != noErr { step("set parameter \(id) scope \(scope) element \(el) = \(v)", st) }
    }

    func render(frames: Int, automation: [Automation]) -> ([Float], [Float], OSStatus) {
        var l = [Float](repeating: 0, count: frames), rr = [Float](repeating: 0, count: frames)
        let abl = AudioBufferList.allocate(maximumBuffers: 2)
        defer { free(abl.unsafeMutablePointer) }
        var pending = automation.sorted { $0.frame < $1.frame }[...]
        var pos = 0
        var firstErr: OSStatus = noErr
        l.withUnsafeMutableBufferPointer { lp in
            rr.withUnsafeMutableBufferPointer { rp in
                while pos < frames {
                    while let a = pending.first, a.frame <= pos {
                        AudioUnitSetParameter(au, a.param, kScopeInput, a.element, a.value, 0)
                        pending = pending.dropFirst()
                    }
                    // A change that falls inside a block cuts the block short, so the parameter is set exactly at its frame.
                    var n = min(blockSize, frames - pos)
                    if let a = pending.first, a.frame - pos < n { n = a.frame - pos }
                    abl[0] = AudioBuffer(mNumberChannels: 1, mDataByteSize: UInt32(n * 4), mData: UnsafeMutableRawPointer(lp.baseAddress! + pos))
                    abl[1] = AudioBuffer(mNumberChannels: 1, mDataByteSize: UInt32(n * 4), mData: UnsafeMutableRawPointer(rp.baseAddress! + pos))
                    var flags = AudioUnitRenderActionFlags()
                    var ts = AudioTimeStamp()
                    ts.mSampleTime = Float64(pos); ts.mFlags = .sampleTimeValid
                    let st = AudioUnitRender(au, &flags, &ts, 0, UInt32(n), abl.unsafeMutablePointer)
                    if st != noErr && firstErr == noErr { firstErr = st }
                    // The unit may hand back its own buffers; copy if so.
                    if let d = abl[0].mData, d != UnsafeMutableRawPointer(lp.baseAddress! + pos) { memcpy(lp.baseAddress! + pos, d, n * 4) }
                    if let d = abl[1].mData, d != UnsafeMutableRawPointer(rp.baseAddress! + pos) { memcpy(rp.baseAddress! + pos, d, n * 4) }
                    pos += n
                }
            }
        }
        step("AudioUnitRender, \(frames) frames in blocks of up to \(blockSize)", firstErr)
        return (l, rr, firstErr)
    }
}

struct RenderResult { var l: [Float]; var r: [Float]; var steps: [Step]; var status: OSStatus }

func run(_ s: Scenario, preset: NSDictionary?) -> RenderResult {
    guard let u = Unit() else { return RenderResult(l: [], r: [], steps: [Step(name: "AudioComponentInstanceNew", status: -1)], status: -1) }
    u.configure(preset: preset, mode: s.presetMode, factoryPreset: s.factoryPreset, bedTag: s.bedTag, objects: s.objects, globalProps: s.globalProps, bedProps: s.bedProps)
    u.installCallback(0, s.bedSignals)
    for (i, o) in s.objects.enumerated() { u.installCallback(AudioUnitElement(1 + i), [o.signal]) }
    let st = u.step("AudioUnitInitialize", AudioUnitInitialize(u.au))
    if st != noErr { return RenderResult(l: [], r: [], steps: u.steps, status: st) }
    for (id, v) in s.bedParams { u.setParam(id, kScopeInput, 0, v) }
    for (i, o) in s.objects.enumerated() {
        let el = AudioUnitElement(1 + i)
        u.setParam(pAzimuth, kScopeInput, el, o.azimuth); u.setParam(pElevation, kScopeInput, el, o.elevation)
        u.setParam(pDistance, kScopeInput, el, o.distance)
        for (id, v) in o.params.sorted(by: { $0.key < $1.key }) { u.setParam(id, kScopeInput, el, v) }
    }
    for (id, v) in s.globalParams.sorted(by: { $0.key < $1.key }) { u.step("set global parameter \(id) = \(v)", AudioUnitSetParameter(u.au, id, kScopeGlobal, 0, v, 0)) }
    if s.sleepAfterInit > 0 { Thread.sleep(forTimeInterval: s.sleepAfterInit) }
    let (l, rr, rs) = u.render(frames: s.frames, automation: s.automation)
    return RenderResult(l: l, r: rr, steps: u.steps, status: rs)
}

// MARK: - unit facts

func cfDescribe(_ v: CFTypeRef) -> Any {
    if let s = v as? String { return s }
    if let n = v as? NSNumber { return n }
    if let u = v as? URL { return u.absoluteString }
    if let d = v as? NSDictionary, JSONSerialization.isValidJSONObject(d) { return d }
    return String(describing: v)
}

/// Properties whose value is a C string copied into the caller's buffer (file paths), not a CF object.
let cStringProps: Set<AudioUnitPropertyID> = [3201, 3203, 3207, 3209, 3213, 3247, 3260, 3262, 3264, 5681, 5682]

func readProperty(_ u: AudioUnit, _ id: AudioUnitPropertyID, _ scope: AudioUnitScope, _ el: AudioUnitElement, cf: Bool) -> [String: Any] {
    var size: UInt32 = 0
    var writable: DarwinBoolean = false
    let ist = AudioUnitGetPropertyInfo(u, id, scope, el, &size, &writable)
    if ist != noErr { return ["info_status": Int(ist)] }
    var out: [String: Any] = ["size": Int(size), "writable": writable.boolValue]
    if cf {
        var ref: Unmanaged<CFTypeRef>? = nil
        var sz = UInt32(MemoryLayout<Unmanaged<CFTypeRef>?>.size)
        if size != sz { out["note"] = "not pointer sized, not read as a CF object"; return out }
        let st = AudioUnitGetProperty(u, id, scope, el, &ref, &sz)
        out["get_status"] = Int(st)
        if st == noErr, let rf = ref { out["value"] = cfDescribe(rf.takeRetainedValue()) }
        return out
    }
    var buf = [UInt8](repeating: 0, count: max(Int(size), 16) + 4096)
    var sz = max(size, 1)
    if cStringProps.contains(id) { sz = UInt32(buf.count - 1) }
    let st = AudioUnitGetProperty(u, id, scope, el, &buf, &sz)
    out["get_status"] = Int(st)
    if st == noErr {
        out["returned_size"] = Int(sz)
        if cStringProps.contains(id) {
            let n = buf.prefix(Int(sz)).firstIndex(of: 0) ?? Int(sz)
            out["as_cstring"] = String(decoding: buf.prefix(n), as: UTF8.self)
            return out
        }
        buf.withUnsafeBytes { p in
            if sz == 4 { out["as_uint32"] = Int(p.load(as: UInt32.self)); out["as_float32"] = Double(p.load(as: Float.self)) }
            else if sz == 8 { out["as_float64"] = p.load(as: Double.self); out["as_uint64_hex"] = String(p.load(as: UInt64.self), radix: 16) }
            else if sz == 1 { out["as_uint8"] = Int(p.load(as: UInt8.self)) }
            else if sz % 4 == 0 && sz <= 64 { out["as_float32s"] = (0..<Int(sz) / 4).map { Double(p.load(fromByteOffset: $0 * 4, as: Float.self)) } }
        }
    }
    return out
}

let globalPodProps: [AudioUnitPropertyID] = [10, 26, 1005, 3013, 3100, 3101, 3108, 3110, 3111, 3112, 3113, 3114, 3116, 3223, 3250, 3251, 3265, 3266, 3267, 3274, 3296, 5680,
                                             3201, 3203, 3213, 3260, 3262]
let globalCFProps: [AudioUnitPropertyID] = [3279]
let inputPodProps: [AudioUnitPropertyID] = [3000, 3003, 3005, 3010, 3013, 3103, 3109, 3214, 3236, 3242]

func readbackProperties(_ u: AudioUnit, inputElements: [AudioUnitElement]) -> [String: Any] {
    var g: [String: Any] = [:]
    for id in globalPodProps { g[String(id)] = readProperty(u, id, kScopeGlobal, 0, cf: false) }
    for id in globalCFProps { g[String(id)] = readProperty(u, id, kScopeGlobal, 0, cf: true) }
    var ins: [String: Any] = [:]
    for el in inputElements {
        var e: [String: Any] = [:]
        for id in inputPodProps { e[String(id)] = readProperty(u, id, kScopeInput, el, cf: false) }
        ins[String(el)] = e
    }
    return ["global": g, "input": ins]
}

func parameterList(_ u: AudioUnit, _ scope: AudioUnitScope, _ el: AudioUnitElement) -> [[String: Any]] {
    var size: UInt32 = 0
    guard AudioUnitGetPropertyInfo(u, kAudioUnitProperty_ParameterList, scope, el, &size, nil) == noErr, size > 0 else { return [] }
    var ids = [AudioUnitParameterID](repeating: 0, count: Int(size) / 4)
    guard AudioUnitGetProperty(u, kAudioUnitProperty_ParameterList, scope, el, &ids, &size) == noErr else { return [] }
    return ids.map { id in
        var info = AudioUnitParameterInfo()
        var isz = UInt32(MemoryLayout<AudioUnitParameterInfo>.size)
        let st = AudioUnitGetProperty(u, kAudioUnitProperty_ParameterInfo, scope, id, &info, &isz)
        var name = ""
        if st == noErr {
            if info.flags.contains(.flag_HasCFNameString), let cf = info.cfNameString {
                name = cf.takeUnretainedValue() as String
                if info.flags.contains(.flag_CFNameRelease) { cf.release() }
            } else {
                name = withUnsafeBytes(of: info.name) { String(cString: Array($0.bindMemory(to: CChar.self)) + [0]) }
            }
        }
        var v: AudioUnitParameterValue = 0
        let gst = AudioUnitGetParameter(u, id, scope, el, &v)
        return ["id": Int(id), "name": name, "info_status": Int(st), "unit": Int(info.unit.rawValue), "min": Double(info.minValue), "max": Double(info.maxValue),
                "default": Double(info.defaultValue), "flags_hex": String(info.flags.rawValue, radix: 16), "current": Double(v), "get_status": Int(gst)]
    }
}

func factoryPresets(_ u: AudioUnit) -> [[String: Any]] {
    var arr: Unmanaged<CFArray>? = nil
    var sz = UInt32(MemoryLayout<Unmanaged<CFArray>?>.size)
    guard AudioUnitGetProperty(u, kAudioUnitProperty_FactoryPresets, kScopeGlobal, 0, &arr, &sz) == noErr, let a = arr?.takeRetainedValue() else { return [] }
    return (0..<CFArrayGetCount(a)).map { i in
        let p = CFArrayGetValueAtIndex(a, i)!.assumingMemoryBound(to: AUPreset.self).pointee
        return ["number": Int(p.presetNumber), "name": (p.presetName?.takeUnretainedValue() as String?) ?? ""]
    }
}

/// The properties that say which room and which IR files are in use, pulled out of a readback.
func propSummary(_ rb: [String: Any]) -> [String: Any] {
    let g = rb["global"] as? [String: Any] ?? [:]
    func f(_ id: Int, _ k: String) -> Any { (g[String(id)] as? [String: Any])?[k] ?? NSNull() }
    return ["output_type_3100": f(3100, "as_uint32"), "hrtf_type_3114": f(3114, "as_uint32"), "custom_hrir_path_3201": f(3201, "as_cstring"),
            "early_room_ir_path_3260": f(3260, "as_cstring"), "late_reverb_ir_path_3262": f(3262, "as_cstring"),
            "post_processing_drr_db_3265": f(3265, "as_float32"), "post_processing_room_type_3266": f(3266, "as_uint32"),
            "room_on_3267": f(3267, "as_uint32"), "internal_reverb_on_1005": f(1005, "as_uint32"), "dynamics_on_3112": f(3112, "as_uint32"),
            "lfe_lowpass_hz_3108": f(3108, "as_float32")]
}

func unitFacts(preset: NSDictionary?, mode: PresetMode, factoryPreset: Int32 = 1) -> [String: Any] {
    guard let u = Unit() else { return ["error": "AudioComponentInstanceNew failed"] }
    var out: [String: Any] = [:]
    out["factory_presets"] = factoryPresets(u.au)
    out["properties_fresh_instance"] = readbackProperties(u.au, inputElements: [0])
    out["latency_seconds_fresh_instance"] = getProp(u.au, kAudioUnitProperty_Latency, kScopeGlobal, 0, Float64(0)).1
    u.configure(preset: preset, mode: mode, factoryPreset: factoryPreset, bedTag: kAudioChannelLayoutTag_Atmos_7_1_4, objects: [ObjectSpec()], globalProps: [])
    out["properties_after_configure"] = readbackProperties(u.au, inputElements: [0, 1])
    u.installCallback(0, []); u.installCallback(1, [[1]])
    u.step("AudioUnitInitialize", AudioUnitInitialize(u.au))
    let lat = getProp(u.au, kAudioUnitProperty_Latency, kScopeGlobal, 0, Float64(0))
    let tail = getProp(u.au, kAudioUnitProperty_TailTime, kScopeGlobal, 0, Float64(0))
    out["latency"] = ["status": Int(lat.0), "seconds": lat.1, "samples_at_48k": lat.1 * fs]
    out["tail_time"] = ["status": Int(tail.0), "seconds": tail.1]
    out["element_count"] = ["input": Int(getProp(u.au, kAudioUnitProperty_ElementCount, kScopeInput, 0, UInt32(0)).1),
                            "output": Int(getProp(u.au, kAudioUnitProperty_ElementCount, kScopeOutput, 0, UInt32(0)).1)]
    out["parameters"] = ["global": parameterList(u.au, kScopeGlobal, 0), "input_element_0_bed": parameterList(u.au, kScopeInput, 0),
                         "input_element_1_object": parameterList(u.au, kScopeInput, 1), "output": parameterList(u.au, kScopeOutput, 0)]
    let after = readbackProperties(u.au, inputElements: [0, 1])
    out["properties_after_initialize"] = after
    out["summary"] = propSummary(after)
    var cls: Unmanaged<CFPropertyList>? = nil
    var sz = UInt32(MemoryLayout<Unmanaged<CFPropertyList>?>.size)
    if AudioUnitGetProperty(u.au, kAudioUnitProperty_ClassInfo, kScopeGlobal, 0, &cls, &sz) == noErr, let c = cls?.takeRetainedValue() as? NSDictionary {
        var keys: [String: Any] = [:]
        for (k, v) in c {
            guard let ks = k as? String else { continue }
            if ks == "data" || ks == "AUSMChannelOverrides" { keys[ks] = ks == "data" ? "(\((v as? Data)?.count ?? 0) bytes)" : "(\((v as? NSArray)?.count ?? 0) entries)"; continue }
            keys[ks] = JSONSerialization.isValidJSONObject([v]) ? v : String(describing: v)
        }
        out["class_info_read_back_after_load"] = keys
        if let ov = c["AUSMChannelOverrides"] as? NSArray, JSONSerialization.isValidJSONObject(ov) { out["channel_overrides_read_back"] = ov }
    }
    out["configure_steps"] = u.steps.map { ["step": $0.name, "status": Int($0.status)] }
    return out
}

// MARK: - scenario list

let azimuths: [Float] = [0, 30, -30, 90, -90, 110, -110, 150, -150, 180]
let objectPositions: [(Float, Float, Float)] = {
    var p: [(Float, Float, Float)] = []
    for el: Float in [0, 30, 60, -30] { for az in azimuths { p.append((az, el, 1)) } }
    p.append((0, 90, 1))
    return p
}()
/// Positions rendered with every reverb blend variant (the others get the preset's own blend only).
let variantPositions: [(Float, Float)] = [(0, 0), (30, 0), (90, 0)]
let distances: [Float] = [0.25, 0.5, 2, 5]

func posName(_ az: Float, _ el: Float, _ d: Float) -> String {
    func n(_ v: Float) -> String { (v < 0 ? "m" : "p") + String(format: "%03d", Int(abs(v))) }
    return "az\(n(az))_el\(n(el))_d\(String(format: "%.2f", d))"
}

let blendVariants: [(String, [AudioUnitParameterID: Float])] = [
    ("default", [:]),
    ("blend8_000", [pReverbBlend: 0]), ("blend8_100", [pReverbBlend: 100]),
    ("blend35_000", [pPostProcBlend: 0]), ("blend35_100", [pPostProcBlend: 100]),
]

let bedLayouts: [(String, AudioChannelLayoutTag, [String])] = [
    ("bed714", kAudioChannelLayoutTag_Atmos_7_1_4, ["L", "R", "C", "LFE", "Ls", "Rs", "Rls", "Rrs", "Vhl", "Vhr", "Ltr", "Rtr"]),
    ("bed51", kAudioChannelLayoutTag_MPEG_5_1_A, ["L", "R", "C", "LFE", "Ls", "Rs"]),
    ("bed712", kAudioChannelLayoutTag_Atmos_7_1_2, ["L", "R", "C", "LFE", "Ls", "Rs", "Rls", "Rrs", "Ltm", "Rtm"]),
]

func impulseOn(_ ch: Int, of n: Int) -> [[Float]] { (0..<n).map { $0 == ch ? [1] : [] } }

func buildScenarios() -> [Scenario] {
    var s: [Scenario] = []
    // 2. object impulse responses
    var positions = objectPositions.map { ($0.0, $0.1, $0.2, false) }
    for az: Float in [0, 30] { for d in distances { positions.append((az, 0, d, true)) } }
    for (az, el, d, allVariants) in positions {
        let full = allVariants || variantPositions.contains { $0.0 == az && $0.1 == el }
        for (vn, vp) in blendVariants where full || vn == "default" {
            var sc = Scenario(name: "object_\(posName(az, el, d))_\(vn)", group: "object_ir")
            sc.objects = [ObjectSpec(azimuth: az, elevation: el, distance: d, params: vp, signal: [1])]
            sc.meta = ["azimuth": az, "elevation": el, "distance": d, "variant": vn, "params": Dictionary(uniqueKeysWithValues: vp.map { (String($0.key), $0.value) })]
            s.append(sc)
        }
    }
    // blend sweep at one position, both blend parameters
    for (pid, pn) in [(pReverbBlend, "blend8"), (pPostProcBlend, "blend35")] {
        for b: Float in [10, 30, 50, 70, 90] {
            var sc = Scenario(name: "object_\(posName(30, 0, 1))_\(pn)_\(String(format: "%03d", Int(b)))", group: "object_ir")
            sc.objects = [ObjectSpec(azimuth: 30, elevation: 0, distance: 1, params: [pid: b], signal: [1])]
            sc.meta = ["azimuth": 30, "elevation": 0, "distance": 1, "variant": "\(pn)_\(Int(b))", "params": [String(pid): b]]
            s.append(sc)
        }
    }
    // two sources in one instance, to compare with the sum of the same sources rendered alone
    var pair = Scenario(name: "together_object_az30_and_object_azm110", group: "together")
    pair.objects = [ObjectSpec(azimuth: 30, signal: [1]), ObjectSpec(azimuth: -110, signal: [1])]
    pair.meta = ["sources": ["object az 30", "object az -110"], "signal": "unit impulse on each at sample 0"]
    s.append(pair)
    var bedObj = Scenario(name: "together_bed_L_and_object_azm110", group: "together")
    bedObj.bedSignals = impulseOn(0, of: 12); bedObj.objects = [ObjectSpec(azimuth: -110, signal: [1])]
    bedObj.meta = ["sources": ["bed channel L", "object az -110"], "signal": "unit impulse on each at sample 0"]
    s.append(bedObj)
    // 3. bed impulses
    for (ln, tag, labels) in bedLayouts {
        for (ci, lab) in labels.enumerated() {
            for (vn, vp) in blendVariants {
                var sc = Scenario(name: "\(ln)_\(String(format: "%02d", ci))_\(lab)_\(vn)", group: "bed_ir")
                sc.bedTag = tag; sc.bedSignals = impulseOn(ci, of: labels.count); sc.bedParams = vp
                sc.meta = ["layout": ln, "channel_index": ci, "channel": lab, "variant": vn]
                if ln != "bed714" && vn != "default" { sc.storeWav = false }
                s.append(sc)
            }
        }
    }
    // 4. moving source, -90 -> +90 over 2 s, parameter updated at every 512-frame block; then 0.5 s holding at +90
    let moveFrames = 96000, total = 120000
    var ramp: [Automation] = []
    var f = 0
    while f <= moveFrames { ramp.append(Automation(frame: f, element: 1, param: pAzimuth, value: Float(-90 + 180 * Double(f) / Double(moveFrames)))); f += blockSize }
    for (sn, sig) in [("noise", whiteNoise(seed: 1234, frames: total, rms: 0.1)), ("tone1k", tone(freq: 1000, frames: total, amp: 0.25))] {
        for (vn, vp) in [("default", [:]), ("blend35_000", [pPostProcBlend: Float(0)])] as [(String, [AudioUnitParameterID: Float])] where sn == "noise" || vn == "default" {
            var sc = Scenario(name: "moving_az_m90_to_p90_2s_\(sn)_\(vn)", group: "moving")
            sc.objects = [ObjectSpec(azimuth: -90, elevation: 0, distance: 1, params: vp, signal: sig)]
            sc.frames = total; sc.automation = ramp; sc.truncate = false
            sc.meta = ["signal": sn, "variant": vn, "azimuth_from": -90, "azimuth_to": 90, "move_frames": moveFrames, "update_every_frames": blockSize,
                       "input_rms": sn == "noise" ? 0.1 : 0.25 / 2.0.squareRoot()]
            s.append(sc)
        }
    }
    // step changes on a 1 kHz tone, set in the middle of a 512-frame block (frame 24264 = 47 * 512 + 200), to time crossfades and gain ramps
    let stepFrame = 47 * blockSize + 200, stepTotal = 36000
    for (vn, vp) in [("default", [:]), ("blend35_000", [pPostProcBlend: Float(0)])] as [(String, [AudioUnitParameterID: Float])] {
        let sig = tone(freq: 1000, frames: stepTotal, amp: 0.25)
        let changes: [(String, Float, AudioUnitParameterID, Float, String)] = [
            ("step_az_m90_to_p90", -90, pAzimuth, 90, "azimuth -90 -> +90"), ("step_az_p000_to_p005", 0, pAzimuth, 5, "azimuth 0 -> 5"),
            ("step_gain_0_to_m20dB", 0, pGain, -20, "gain 0 dB -> -20 dB"), ("step_distance_1_to_5", 0, pDistance, 5, "distance 1 -> 5"),
        ]
        for (cn, az0, pid, val, text) in changes {
            var a = Scenario(name: "\(cn)_tone1k_\(vn)", group: "step")
            a.objects = [ObjectSpec(azimuth: az0, params: vp, signal: sig)]
            a.frames = stepTotal
            a.automation = [Automation(frame: stepFrame, element: 1, param: pid, value: val)]
            a.truncate = false; a.meta = ["signal": "tone1k", "variant": vn, "step_frame": stepFrame, "change": text, "input_peak": 0.25]
            s.append(a)
        }
    }
    // 5. steady white noise, 5 s, RMS 0.1 (-20 dBFS)
    let nf = 240000
    for (nn, az, el) in [("front", Float(0), Float(0)), ("az_m90", -90, 0), ("az_p90", 90, 0)] {
        var sc = Scenario(name: "noise_object_\(nn)", group: "noise")
        sc.objects = [ObjectSpec(azimuth: az, elevation: el, distance: 1, signal: whiteNoise(seed: 42, frames: nf, rms: 0.1))]
        sc.frames = nf; sc.truncate = false; sc.inputRms = 0.1; sc.storeWav = nn != "az_p90"
        sc.meta = ["azimuth": az, "elevation": el, "signal": "white noise, uniform, seed 42, rms 0.1"]
        s.append(sc)
    }
    for (nn, mask) in [("full_bed_714_all_channels", Array(0..<12)), ("full_bed_714_without_lfe", [0, 1, 2, 4, 5, 6, 7, 8, 9, 10, 11]), ("bed_714_lfe_only", [3]), ("bed_714_L_only", [0])] {
        var sc = Scenario(name: "noise_\(nn)", group: "noise")
        sc.bedSignals = (0..<12).map { mask.contains($0) ? whiteNoise(seed: 100 + UInt64($0), frames: nf, rms: 0.1) : [] }
        sc.frames = nf; sc.truncate = false; sc.inputRms = 0.1 * Double(mask.count).squareRoot(); sc.storeWav = false
        sc.meta = ["channels": mask, "signal": "independent white noise per channel, uniform, seeds 100+channel, rms 0.1 each; input_rms is the root-sum-square over channels"]
        s.append(sc)
    }
    return s
}

// MARK: - envelopes for moving / step renders

func rmsEnvelope(_ x: [Float], window: Int) -> [Double] {
    stride(from: 0, to: x.count - window + 1, by: window).map { i in
        var e = 0.0
        for j in i..<(i + window) { e += Double(x[j]) * Double(x[j]) }
        return r(db10(e / Double(window)), 2)
    }
}

/// First and last sample (relative to the step) where the output differs from a reference render without the change by more than 1% of peak,
/// and the 10-90% time of the envelope transition.
func transition(_ x: [Float], stepFrame: Int, window: Int = 48) -> [String: Any] {
    func env(_ i: Int) -> Double { var e = 0.0; for j in i..<(i + window) { e += Double(x[j]) * Double(x[j]) }; return (e / Double(window)).squareRoot() }
    let before = env(stepFrame - 4 * window), after = env(x.count - 4096)
    var t10 = -1, t90 = -1, settle = -1
    let span = after - before
    if abs(span) < 1e-9 { return ["before_rms": sig(before), "after_rms": sig(after), "note": "no level change"] }
    var i = stepFrame - 2048
    while i < x.count - 4096 {
        let p = (env(i) - before) / span
        if t10 < 0 && p >= 0.1 { t10 = i - stepFrame }
        if t90 < 0 && p >= 0.9 { t90 = i - stepFrame }
        if abs(p - 1) > 0.02 { settle = i - stepFrame + 1 }
        i += 1
    }
    return ["before_rms": sig(before), "after_rms": sig(after), "level_change_db": r(db20(after / before), 2),
            "t10_samples_after_step": t10, "t90_samples_after_step": t90, "settled_within_2pct_samples_after_step": settle,
            "note": "envelope = RMS over a sliding 48-sample window starting at the given sample; times are window start positions relative to the block where the parameter changed"]
}

// MARK: - main

let args = CommandLine.arguments
guard args.count >= 3 else { print("usage: apap-oracle <dir with logic/ and Presets/> <output dir> [--only key] [--serial] [--probe]"); exit(2) }
let presetRoot = args[1], outRoot = args[2]
let onlyKey: String? = args.firstIndex(of: "--only").map { args[$0 + 1] }
let serial = args.contains("--serial")

let presetSets: [(String, String)] = [
    ("logic-general", "logic/aumx-3dem-appl-headphone-general-multichannel.aupreset"),
    ("logic-movie", "logic/aumx-3dem-appl-headphone-movie-multichannel.aupreset"),
    ("system-general", "Presets/aumx-3dem-appl-headphone-general-multichannel.aupreset"),
]

let lock = NSLock()

/// --experiment: a few one-off renders with a compact printout, for settling how the unit must be driven. Edit the list freely.
func experiments(preset: NSDictionary?) {
    func e(_ x: ArraySlice<Float>) -> Double { var s = 0.0; for v in x { s += Double(v) * Double(v) }; return s }
    func show(_ sc: Scenario) {
        let res = run(sc, preset: preset)
        let bad = res.steps.filter { $0.status != noErr }.map { "\($0.name)=\($0.status)" }
        if res.l.isEmpty { print("\(sc.name): no output \(bad)"); return }
        let at = (sc.meta["impulse_at"] as? Int) ?? 0
        let n = res.l.count
        let headL = e(res.l[at..<min(n, at + 200)]), headR = e(res.r[at..<min(n, at + 200)])
        let tail = e(res.l[min(n, at + 250)..<n]) + e(res.r[min(n, at + 250)..<n])
        var pk = 0; var pv: Float = 0
        for i in at..<n where abs(res.l[i]) > pv { pv = abs(res.l[i]); pk = i }
        print(String(format: "%@: head L %.2f dB R %.2f dB, tail after 250 %.2f dB, peak L %.4f at +%d %@", sc.name as NSString, db10(headL), db10(headR), db10(tail), pv, pk - at, bad.joined(separator: ",") as NSString))
        if args.contains("--keep") { try? FileManager.default.createDirectory(atPath: outRoot + "/experiments", withIntermediateDirectories: true); writeWav(outRoot + "/experiments/" + sc.name + ".wav", res.l, res.r, frames: n) }
    }
    func obj(_ name: String, _ edit: (inout Scenario) -> Void) {
        var sc = Scenario(name: name, group: "experiment")
        sc.objects = [ObjectSpec(azimuth: 30, elevation: 0, distance: 1, signal: [1])]
        sc.frames = 24000
        edit(&sc); show(sc)
    }
    // How long the room filters take to load: without a wait the tail is missing
    for w in [0, 0.05, 0.3, 2.0] { obj("wait_\(w)_s") { $0.sleepAfterInit = w } }
    // Whether the source mode or the channel label of a mono input changes how it is rendered (measured: no, except bypass)
    for mode: UInt32 in [0, 1, 2, 3] { obj("object_source_mode_\(mode)") { $0.objects[0].sourceMode = mode } }
    for label: AudioChannelLabel in [kAudioChannelLabel_Mono, kAudioChannelLabel_Center, kAudioChannelLabel_Unknown] { obj("object_channel_label_\(label)") { $0.objects[0].channelLabel = label } }
    // The direct sound alone at a few directions, to see where the unit takes a direction to
    for (az, el) in [(0, 0), (30, 0), (90, 0), (180, 0), (0, 40), (0, 90), (0, -40)] as [(Float, Float)] {
        obj("direct_az\(Int(az))_el\(Int(el))") { $0.objects[0].azimuth = az; $0.objects[0].elevation = el; $0.objects[0].params = [pPostProcBlend: 0] }
    }
    // Whether a source size (parameters 25, 26, 27: width, height, depth) changes anything; the unit reports SourceExtent unsupported
    for v: Float in [0, 0.5, 1, 10, 90, 360] {
        obj("size_\(v)") { $0.objects[0].params = [25: v, 26: v, 27: v] }
    }
    obj("size_width_only_90") { $0.objects[0].params = [25: 90] }
}

/// --mix <in.f32> <out.f32> [azimuth,elevation,distance per object]: renders a recording held as interleaved float32, a
/// 7.1.2 bed (L R C LFE Ls Rs Rls Rrs Ltm Rtm) then one mono channel per object, with the preset of --only
/// (logic-general by default). Writes interleaved stereo float32 of the same length, still delayed by the unit's latency.
if let at = args.firstIndex(of: "--mix") {
    let places = args[(at + 3)...].prefix { !$0.hasPrefix("--") }.map { $0.split(separator: ",").map { Float($0)! } }
    let channels = 10 + places.count
    guard let data = FileManager.default.contents(atPath: args[at + 1]) else { print("cannot read \(args[at + 1])"); exit(1) }
    let frames = data.count / 4 / channels
    var planar = [[Float]](repeating: [Float](repeating: 0, count: frames), count: channels)
    data.withUnsafeBytes { raw in
        let samples = raw.bindMemory(to: Float.self)
        for i in 0..<frames { for c in 0..<channels { planar[c][i] = samples[i * channels + c] } }
    }
    var sc = Scenario(name: "mix", group: "mix")
    sc.bedTag = kAudioChannelLayoutTag_Atmos_7_1_2
    sc.bedSignals = Array(planar[0..<10])
    sc.objects = places.enumerated().map { ObjectSpec(azimuth: $1[0], elevation: $1[1], distance: $1[2], signal: planar[10 + $0]) }
    sc.frames = frames
    let key = onlyKey ?? "logic-general"
    let res = run(sc, preset: NSDictionary(contentsOfFile: presetRoot + "/" + presetSets.first { $0.0 == key }!.1))
    for s in res.steps where s.status != noErr { print("\(s.name): \(s.status)") }
    var out = [Float](repeating: 0, count: frames * 2)
    for i in 0..<min(frames, res.l.count) { out[2 * i] = res.l[i]; out[2 * i + 1] = res.r[i] }
    _ = out.withUnsafeBufferPointer { FileManager.default.createFile(atPath: args[at + 2], contents: Data(buffer: $0)) }
    print("\(frames) frames, \(places.count) objects, preset \(key)")
    exit(res.status == noErr ? 0 : 1)
}

if args.contains("--experiment") {
    let key = onlyKey ?? "logic-general"
    let file = presetSets.first { $0.0 == key }!.1
    experiments(preset: NSDictionary(contentsOfFile: presetRoot + "/" + file))
    exit(0)
}

/// --direction-grid: direct sound only (post-processing blend 0) for one object on a grid of directions, 256 frames each,
/// written as raw float32 (left then right per direction, azimuth outer loop, elevation inner) to <out>/<key>/direction-grid.f32.
if args.contains("--direction-grid") {
    let step: Float = 5
    for (key, file) in presetSets where onlyKey == nil || onlyKey == key {
        let preset = NSDictionary(contentsOfFile: presetRoot + "/" + file)
        var dirs: [(Float, Float)] = []
        var az: Float = -180
        while az < 180 { var el: Float = -90; while el <= 90 { dirs.append((az, el)); el += step }; az += step }
        let n = 256
        var out = [Float](repeating: 0, count: dirs.count * 2 * n)
        out.withUnsafeMutableBufferPointer { op in
            let base = op.baseAddress!
            DispatchQueue.concurrentPerform(iterations: dirs.count) { i in
                var sc = Scenario(name: "grid", group: "grid")
                sc.objects = [ObjectSpec(azimuth: dirs[i].0, elevation: dirs[i].1, distance: 1, params: [pPostProcBlend: 0], signal: [1])]
                sc.frames = n
                let res = run(sc, preset: preset)
                if res.l.count == n { for j in 0..<n { base[(i * 2) * n + j] = res.l[j]; base[(i * 2 + 1) * n + j] = res.r[j] } }
            }
        }
        try? FileManager.default.createDirectory(atPath: outRoot + "/" + key, withIntermediateDirectories: true)
        out.withUnsafeBytes { try? Data($0).write(to: URL(fileURLWithPath: outRoot + "/" + key + "/direction-grid.f32")) }
        print("\(key): \(dirs.count) directions (azimuth -180..175, elevation -90..90, step \(step)), \(n) frames each")
    }
    exit(0)
}

func processPreset(key: String, file: String) {
    let path = presetRoot + "/" + file
    guard let preset = NSDictionary(contentsOfFile: path) else { print("cannot read \(path)"); return }
    let outDir = outRoot + "/" + key
    try? FileManager.default.createDirectory(atPath: outDir, withIntermediateDirectories: true)
    let scenarios = buildScenarios()
    var results = [RenderResult?](repeating: nil, count: scenarios.count)
    let work: (Int) -> Void = { i in
        let res = run(scenarios[i], preset: preset)
        lock.lock(); results[i] = res; lock.unlock()
    }
    if serial { for i in 0..<scenarios.count { work(i) } } else { DispatchQueue.concurrentPerform(iterations: scenarios.count, execute: work) }

    var byName: [String: ([Float], [Float])] = [:]
    var responses: [String: Any] = [:]
    var failures: [[String: Any]] = []
    var stepLog: [[String: Any]] = []
    for (i, sc) in scenarios.enumerated() {
        let res = results[i]!
        if i == 0 { stepLog = res.steps.map { ["step": $0.name, "status": Int($0.status)] } }
        let bad = res.steps.filter { $0.status != noErr }
        if !bad.isEmpty { failures.append(["scenario": sc.name, "failed_steps": bad.map { ["step": $0.name, "status": Int($0.status)] }]) }
        if res.l.isEmpty { continue }
        byName[sc.name] = (res.l, res.r)
        var entry = analyze(res.l, res.r, inputRms: sc.inputRms)
        entry["group"] = sc.group
        for (k, v) in sc.meta { entry[k] = v }
        entry["frames_rendered"] = sc.frames
        // stored length: to where the energy has fallen 80 dB, at least 4800 frames
        var keep = sc.frames
        if sc.truncate {
            var e = [Double](repeating: 0, count: sc.frames)
            for j in 0..<sc.frames { e[j] = Double(res.l[j]) * Double(res.l[j]) + Double(res.r[j]) * Double(res.r[j]) }
            keep = min(sc.frames, max(4800, decayTimes(e, [80])[0] + 64))
        }
        if sc.storeWav {
            writeWav(outDir + "/" + sc.name + ".wav", res.l, res.r, frames: keep)
            entry["wav"] = sc.name + ".wav"; entry["wav_frames"] = keep
        }
        if sc.group == "moving" {
            entry["rms_db_per_512_frames_left"] = rmsEnvelope(res.l, window: blockSize)
            entry["rms_db_per_512_frames_right"] = rmsEnvelope(res.r, window: blockSize)
        }
        if sc.group == "step", let sf = sc.meta["step_frame"] as? Int {
            entry["transition_left"] = transition(res.l, stepFrame: sf); entry["transition_right"] = transition(res.r, stepFrame: sf)
            // first sample after the step where the output departs from what the unchanged render would give is found against the no-step reference in "derived"
        }
        if sc.group == "bed_ir", (sc.meta["channel"] as? String) == "LFE" {
            entry["lowpass_left"] = lowpassFacts(res.l); entry["lowpass_right"] = lowpassFacts(res.r)
        }
        responses[sc.name] = entry
    }

    // ---- derived quantities
    var derived: [String: Any] = [:]
    func get(_ n: String) -> ([Float], [Float])? { byName[n] }
    let front = "object_\(posName(0, 0, 1))"
    // azimuth sign
    if let a = get("object_\(posName(90, 0, 1))_default") {
        var el = 0.0, er = 0.0
        for v in a.0 { el += Double(v) * Double(v) }
        for v in a.1 { er += Double(v) * Double(v) }
        derived["azimuth_sign"] = ["azimuth_plus_90_left_minus_right_db": r(db10(el) - db10(er), 2),
                                   "convention": el > er ? "positive azimuth = listener's LEFT (output channel 0 louder)" : "positive azimuth = listener's RIGHT (output channel 1 louder)"]
    }
    // which blend parameter acts; direct/room decomposition for an object
    func decomposition(_ full: String, _ direct: String, _ room: String) -> [String: Any]? {
        guard let y = get(full), let d = get(direct), let q = get(room) else { return nil }
        let (a, c, res) = fit2(y, d, q)
        let ed = a * a * energy(d), eq = c * c * energy(q)
        return ["direct_gain_linear": r(a, 5), "direct_gain_db": r(db20(abs(a)), 2), "room_gain_linear_re_blend100": r(c, 5), "room_gain_db_re_blend100": r(db20(abs(c)), 2),
                "direct_energy": sig(ed), "room_energy": sig(eq), "direct_to_room_db": r(db10(ed) - db10(eq), 2), "fit_residual_db": r(db10(res), 1)]
    }
    var blendFacts: [String: Any] = [:]
    for pn in ["blend8", "blend35"] {
        var e: [String: Any] = [:]
        let base = "object_\(posName(30, 0, 1))"
        if let d0 = get("\(base)_\(pn)_000"), let d100 = get("\(base)_\(pn)_100"), let def = get("\(base)_default") {
            e["energy_db_at_0"] = r(db10(energy(d0)), 2); e["energy_db_at_100"] = r(db10(energy(d100)), 2); e["energy_db_default"] = r(db10(energy(def)), 2)
            var diff = 0.0
            for i in 0..<def.0.count { let a = Double(def.0[i] - d0.0[i]), b = Double(def.1[i] - d0.1[i]); diff += a * a + b * b }
            e["difference_default_vs_0_db_re_default"] = r(db10(diff / max(energy(def), 1e-30)), 1)
        }
        var sweep: [String: Any] = [:]
        for b in [10, 30, 50, 70, 90] {
            if let dc = decomposition("\(base)_\(pn)_\(String(format: "%03d", b))", "\(base)_\(pn)_000", "\(base)_\(pn)_100") { sweep[String(b)] = dc }
        }
        if let dc = decomposition("\(base)_default", "\(base)_\(pn)_000", "\(base)_\(pn)_100") { sweep["default"] = dc }
        e["decomposition_y_=_a*response(blend 0)_+_c*response(blend 100)"] = sweep
        blendFacts[pn == "blend8" ? "parameter_8_reverb_blend" : "parameter_35_post_processing_reverb_blend"] = e
    }
    derived["object_blend_az30"] = blendFacts
    // direct path latency
    for v in ["default", "blend8_000", "blend35_000"] {
        if let a = get("\(front)_\(v)") {
            var pk = 0, pv: Float = 0
            for (i, x) in a.0.enumerated() where abs(x) > pv { pv = abs(x); pk = i }
            derived["direct_path_front_\(v)"] = ["first_nonzero_sample_left": a.0.firstIndex { $0 != 0 } ?? -1, "first_sample_above_1e-4_of_peak_left": a.0.firstIndex { abs($0) > 1e-4 * pv } ?? -1,
                                                 "onset_10pct_left": onset(a.0), "onset_10pct_right": onset(a.1), "peak_sample_left": pk, "peak_value_left": sig(Double(pv))]
        }
    }
    // distance
    var dist: [String: Any] = [:]
    for (az, tag) in [(Float(0), "az0"), (Float(30), "az30")] {
        var rows: [String: Any] = [:]
        guard let ref = get("object_\(posName(az, 0, 1))_default") else { continue }
        for d in distances {
            guard let y = get("object_\(posName(az, 0, d))_default") else { continue }
            var row: [String: Any] = ["total_energy_db_re_distance_1": r(db10(energy(y)) - db10(energy(ref)), 2)]
            for (vn, label) in [("blend8", "by_param8"), ("blend35", "by_param35")] {
                if let d0 = get("object_\(posName(az, 0, 1))_\(vn)_000"), let q = get("object_\(posName(az, 0, 1))_\(vn)_100") {
                    let (a, c, res) = fit2(y, d0, q), (a1, c1, _) = fit2(ref, d0, q)
                    row[label] = ["direct_gain_db_re_distance_1": r(db20(abs(a / a1)), 2), "room_gain_db_re_distance_1": c1 != 0 ? r(db20(abs(c / c1)), 2) : -300, "fit_residual_db": r(db10(res), 1)]
                }
            }
            if let yd = get("object_\(posName(az, 0, d))_blend35_000"), let rd = get("object_\(posName(az, 0, 1))_blend35_000") {
                row["direct_only_(blend35=0)_energy_db_re_distance_1"] = r(db10(energy(yd)) - db10(energy(rd)), 2)
                row["direct_only_onset_shift_samples"] = onset(yd.0) - onset(rd.0)
            }
            if let yq = get("object_\(posName(az, 0, d))_blend35_100"), let rq = get("object_\(posName(az, 0, 1))_blend35_100") {
                row["room_only_(blend35=100)_energy_db_re_distance_1"] = r(db10(energy(yq)) - db10(energy(rq)), 2)
            }
            rows[String(d)] = row
        }
        dist[tag] = rows
    }
    derived["distance"] = dist
    // bed channels
    for (ln, _, labels) in bedLayouts {
        var rows: [String: Any] = [:]
        for (ci, lab) in labels.enumerated() {
            let base = "\(ln)_\(String(format: "%02d", ci))_\(lab)"
            guard let y = get("\(base)_default") else { continue }
            var row: [String: Any] = ["energy_total_db": r(db10(energy(y)), 2), "onset_left": onset(y.0), "onset_right": onset(y.1),
                                      "first_nonzero_left": y.0.firstIndex { $0 != 0 } ?? -1, "first_nonzero_right": y.1.firstIndex { $0 != 0 } ?? -1,
                                      "gain_db_at_60hz_left": r(gainAt(y.0, 60), 2), "gain_db_at_60hz_right": r(gainAt(y.1, 60), 2),
                                      "gain_db_at_1khz_left": r(gainAt(y.0, 1000), 2), "gain_db_at_1khz_right": r(gainAt(y.1, 1000), 2)]
            for pn in ["blend8", "blend35"] {
                if let dc = decomposition("\(base)_default", "\(base)_\(pn)_000", "\(base)_\(pn)_100") { row["direct_room_by_\(pn)"] = dc }
                if let d0 = get("\(base)_\(pn)_000") { row["energy_db_\(pn)_000"] = r(db10(energy(d0)), 2) }
                if let d1 = get("\(base)_\(pn)_100") { row["energy_db_\(pn)_100"] = r(db10(energy(d1)), 2) }
            }
            rows[lab] = row
        }
        if let lfe = get("\(ln)_03_LFE_default"), let l = get("\(ln)_00_L_default"), let c = get("\(ln)_02_C_default") {
            func both(_ x: ([Float], [Float]), _ f: Double) -> Double { db10(pow(10, gainAt(x.0, f) / 10) + pow(10, gainAt(x.1, f) / 10)) }
            rows["LFE_vs_front_at_60hz"] = ["lfe_db_two_ear_power": r(both(lfe, 60), 2), "L_db_two_ear_power": r(both(l, 60), 2), "C_db_two_ear_power": r(both(c, 60), 2),
                                            "lfe_minus_L_db": r(both(lfe, 60) - both(l, 60), 2), "lfe_minus_C_db": r(both(lfe, 60) - both(c, 60), 2),
                                            "lfe_left_ear_minus_C_left_ear_db": r(gainAt(lfe.0, 60) - gainAt(c.0, 60), 2)]
        }
        derived["bed_channels_\(ln)"] = rows
    }
    // object bass versus mids, direct only
    var bass: [String: Any] = [:]
    for v in ["default", "blend8_000", "blend35_000"] {
        if let a = get("\(front)_\(v)") {
            bass[v] = ["left_ear_gain_db": ["30hz": r(gainAt(a.0, 30), 2), "60hz": r(gainAt(a.0, 60), 2), "120hz": r(gainAt(a.0, 120), 2), "250hz": r(gainAt(a.0, 250), 2),
                                            "500hz": r(gainAt(a.0, 500), 2), "1khz": r(gainAt(a.0, 1000), 2), "2khz": r(gainAt(a.0, 2000), 2), "4khz": r(gainAt(a.0, 4000), 2), "8khz": r(gainAt(a.0, 8000), 2)]]
        }
    }
    derived["front_object_frequency_response"] = bass
    // step renders against their own pre-step steady state: first sample that departs from periodic continuation
    var stepsOut: [String: Any] = [:]
    for sc in scenarios where sc.group == "step" {
        guard let y = get(sc.name), let sf = sc.meta["step_frame"] as? Int else { continue }
        // 1 kHz at 48 kHz has a 48-sample period, DC has any period: compare with the sample 48*k earlier (taken before the step).
        func firstDeparture(_ x: [Float]) -> Int {
            var pk: Float = 0
            for i in (sf - 480)..<sf { pk = max(pk, abs(x[i])) }
            for i in (sf - 96)..<(sf + 8192) { let refIdx = sf - 480 + ((i - (sf - 480)) % 48); if abs(x[i] - x[refIdx]) > 0.01 * max(pk, 1e-6) { return i - sf } }
            return -9999
        }
        func lastChange(_ x: [Float]) -> Int {
            // last sample where the signal still differs from its final periodic state by more than 1% of the final peak
            let n = x.count; var pk: Float = 0
            for i in (n - 480)..<n { pk = max(pk, abs(x[i])) }
            var last = -9999
            for i in sf..<(n - 480) { let refIdx = n - 480 + ((i - (n - 480)) % 48 + 48) % 48; if abs(x[i] - x[refIdx]) > 0.01 * max(pk, 1e-6) { last = i - sf } }
            return last
        }
        stepsOut[sc.name] = ["first_departure_from_old_state_samples_after_step_left": firstDeparture(y.0), "first_departure_right": firstDeparture(y.1),
                             "last_sample_differing_from_new_steady_state_left": lastChange(y.0), "last_differing_right": lastChange(y.1)]
    }
    derived["step_timing"] = stepsOut

    let facts = unitFacts(preset: preset, mode: .logicSequence)
    let root: [String: Any] = [
        "preset_key": key, "preset_file": file, "sample_rate": fs, "block_size": blockSize,
        "unit_facts": facts,
        "configure_steps_first_scenario": stepLog,
        "scenarios_with_nonzero_status": failures,
        "derived": derived,
        "responses": responses,
    ]
    let data = try! JSONSerialization.data(withJSONObject: root, options: [.prettyPrinted, .sortedKeys])
    try! data.write(to: URL(fileURLWithPath: outDir + "/results.json"))
    print("\(key): \(scenarios.count) scenarios, \(failures.count) with a non-zero status")
}

if args.contains("--probe") {
    // Quick look: unit facts for each way of loading the first preset, printed as JSON.
    let preset = NSDictionary(contentsOfFile: presetRoot + "/" + presetSets[0].1)
    var out: [String: Any] = [:]
    for m in [PresetMode.none, .factoryOnly, .classInfoOnly, .logicSequence] { out[m.rawValue] = unitFacts(preset: preset, mode: m) }
    let data = try! JSONSerialization.data(withJSONObject: out, options: [.prettyPrinted, .sortedKeys])
    FileHandle.standardOutput.write(data)
    exit(0)
}

for (key, file) in presetSets where onlyKey == nil || onlyKey == key { processPreset(key: key, file: file) }
