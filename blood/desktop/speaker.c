// What is written goes through a ring that the writing thread fills and the device's thread empties, without locks.
// The part that knows the system is at the end: Core Audio, WASAPI or ALSA.
#if defined(__linux__) && !defined(_GNU_SOURCE)
#define _GNU_SOURCE // For nanosleep
#endif

#include "speaker.h"

#include <stdatomic.h>
#include <string.h>

#define RING 16384 // Samples per channel, a power of two
#define MOST_CHANNELS 24

static float ring[RING * MOST_CHANNELS];
static uint32_t ring_channels = 2, ring_rate = 48000, device_channels = 0;
static _Atomic uint64_t written, taken, cleared;
static _Atomic bool running;
static _Atomic float wanted_gain = 1.0f;
static float gain = 1.0f;

/// Fill what the device plays next, with silence where there is nothing. Called on the device's thread.
static void take(float *out, uint32_t frames) {
    uint32_t channels = ring_channels;
    uint64_t from = atomic_load_explicit(&taken, memory_order_relaxed);
    uint64_t gone = atomic_load_explicit(&cleared, memory_order_acquire);
    if (from < gone) from = gone;
    uint64_t ready = atomic_load_explicit(&written, memory_order_acquire) - from;
    uint32_t count = !atomic_load_explicit(&running, memory_order_relaxed) ? 0 : ready < frames ? (uint32_t)ready : frames;
    float target = atomic_load_explicit(&wanted_gain, memory_order_relaxed);
    float step = 1.0f / (0.01f * (float)ring_rate);
    for (uint32_t i = 0; i < count; i++) {
        if (gain < target) gain = gain + step > target ? target : gain + step;
        else if (gain > target) gain = gain - step < target ? target : gain - step;
        const float *in = ring + ((from + i) % RING) * channels;
        // At full volume the samples stay as they are
        for (uint32_t c = 0; c < channels; c++) out[i * channels + c] = gain == 1.0f ? in[c] : in[c] * gain;
    }
    memset(out + (size_t)count * channels, 0, (size_t)(frames - count) * channels * sizeof(float));
    atomic_store_explicit(&taken, from + count, memory_order_release);
#ifdef SPEAKER_TAP
    SPEAKER_TAP(out, frames, count);
#endif
}

uint32_t adm_speaker_room(void) {
    // What was cleared takes room until the device has gone past it
    uint64_t from = atomic_load_explicit(&taken, memory_order_acquire);
    return RING - (uint32_t)(atomic_load_explicit(&written, memory_order_relaxed) - from);
}

void adm_speaker_write(const float *samples, size_t count) {
    uint32_t frames = (uint32_t)(count / ring_channels), room = adm_speaker_room();
    if (frames > room) frames = room;
    uint64_t at = atomic_load_explicit(&written, memory_order_relaxed);
    for (uint32_t i = 0; i < frames; i++) memcpy(ring + ((at + i) % RING) * ring_channels, samples + (size_t)i * ring_channels, ring_channels * sizeof(float));
    atomic_store_explicit(&written, at + frames, memory_order_release);
}

void adm_speaker_clear(void) { atomic_store_explicit(&cleared, atomic_load_explicit(&written, memory_order_relaxed), memory_order_release); }

uint64_t adm_speaker_written(void) { return atomic_load_explicit(&written, memory_order_relaxed); }

uint64_t adm_speaker_played(void) {
    uint64_t from = atomic_load_explicit(&taken, memory_order_acquire), gone = atomic_load_explicit(&cleared, memory_order_acquire);
    return from < gone ? gone : from;
}

uint32_t adm_speaker_device_channels(void) { return device_channels; }
void adm_speaker_gain(float to) { atomic_store_explicit(&wanted_gain, to, memory_order_relaxed); }

static void reset(uint32_t rate, uint32_t channels) {
    ring_rate = rate;
    ring_channels = channels;
    atomic_store(&written, 0);
    atomic_store(&taken, 0);
    atomic_store(&cleared, 0);
    atomic_store(&running, false);
}

static uint32_t channels_for(uint32_t wanted) { return wanted <= MOST_CHANNELS && device_channels >= wanted ? wanted : 2; }

#if defined(__APPLE__)

#include <AudioToolbox/AudioToolbox.h>
#include <CoreAudio/CoreAudio.h>

static AudioUnit unit;

static uint32_t count_device_channels(void) {
    AudioDeviceID device = 0;
    UInt32 size = sizeof device;
    AudioObjectPropertyAddress address = {kAudioHardwarePropertyDefaultOutputDevice, kAudioObjectPropertyScopeGlobal, kAudioObjectPropertyElementMain};
    if (AudioObjectGetPropertyData(kAudioObjectSystemObject, &address, 0, NULL, &size, &device) || !device) return 0;
    address = (AudioObjectPropertyAddress){kAudioDevicePropertyStreamConfiguration, kAudioObjectPropertyScopeOutput, kAudioObjectPropertyElementMain};
    _Alignas(AudioBufferList) unsigned char room[2048];
    AudioBufferList *streams = (AudioBufferList *)(void *)room;
    size = sizeof room;
    if (AudioObjectGetPropertyData(device, &address, 0, NULL, &size, streams)) return 2;
    uint32_t channels = 0;
    for (UInt32 i = 0; i < streams->mNumberBuffers; i++) channels += streams->mBuffers[i].mNumberChannels;
    return channels;
}

static OSStatus render(void *context, AudioUnitRenderActionFlags *flags, const AudioTimeStamp *time, UInt32 bus, UInt32 frames, AudioBufferList *data) {
    (void)context, (void)flags, (void)time, (void)bus;
    take(data->mBuffers[0].mData, frames);
    return noErr;
}

uint32_t adm_speaker_open(uint32_t rate, uint32_t channels, uint32_t mask) {
    adm_speaker_close();
    device_channels = count_device_channels();
    if (!device_channels) return 0;
    uint32_t wanted = channels;
    channels = channels_for(wanted);
    reset(rate, channels);
    AudioComponentDescription kind = {.componentType = kAudioUnitType_Output, .componentSubType = kAudioUnitSubType_DefaultOutput, .componentManufacturer = kAudioUnitManufacturer_Apple};
    AudioComponent component = AudioComponentFindNext(NULL, &kind);
    if (!component || AudioComponentInstanceNew(component, &unit)) return 0;
    AudioStreamBasicDescription format = {
        .mSampleRate = rate, .mFormatID = kAudioFormatLinearPCM, .mFormatFlags = kAudioFormatFlagsNativeFloatPacked,
        .mBytesPerPacket = channels * 4, .mFramesPerPacket = 1, .mBytesPerFrame = channels * 4, .mChannelsPerFrame = channels, .mBitsPerChannel = 32
    };
    AURenderCallbackStruct callback = {.inputProc = render};
    if (channels == wanted && channels > 2 && mask) {
        // Tells which loudspeaker each channel is for. Devices without a layout play them in order
        AudioChannelLayout layout = {.mChannelLayoutTag = kAudioChannelLayoutTag_UseChannelBitmap, .mChannelBitmap = mask};
        AudioUnitSetProperty(unit, kAudioUnitProperty_AudioChannelLayout, kAudioUnitScope_Input, 0, &layout, sizeof layout);
    }
    if (AudioUnitSetProperty(unit, kAudioUnitProperty_StreamFormat, kAudioUnitScope_Input, 0, &format, sizeof format)
        || AudioUnitSetProperty(unit, kAudioUnitProperty_SetRenderCallback, kAudioUnitScope_Input, 0, &callback, sizeof callback)
        || AudioUnitInitialize(unit)) {
        adm_speaker_close();
        return 0;
    }
    return channels;
}

void adm_speaker_run(bool on) {
    atomic_store(&running, on);
    if (!unit) return;
    if (on) AudioOutputUnitStart(unit);
    else AudioOutputUnitStop(unit);
}

void adm_speaker_close(void) {
    if (!unit) return;
    AudioOutputUnitStop(unit);
    AudioUnitUninitialize(unit);
    AudioComponentInstanceDispose(unit);
    unit = NULL;
}

#elif defined(_WIN32)

#define WIN32_LEAN_AND_MEAN
#define COBJMACROS
#include <windows.h>
#include <initguid.h>
#include <mmdeviceapi.h>
#include <audioclient.h>
#include <mmreg.h>

// Defined here, as not every SDK library has them
static const GUID ENUMERATOR_CLASS = {0xBCDE0395, 0xE52F, 0x467C, {0x8E, 0x3D, 0xC4, 0x57, 0x92, 0x91, 0x69, 0x2E}};
static const GUID ENUMERATOR = {0xA95664D2, 0x9614, 0x4F35, {0xA7, 0x46, 0xDE, 0x8D, 0xB6, 0x36, 0x17, 0xE6}};
static const GUID CLIENT = {0x1CB9AD4C, 0xDBFA, 0x4C32, {0xB1, 0x78, 0xC2, 0xF5, 0x68, 0xA7, 0x03, 0xB2}};
static const GUID RENDER_CLIENT = {0xF294ACFC, 0x3146, 0x4483, {0xA7, 0xBF, 0xAD, 0xDC, 0xA7, 0xC2, 0x60, 0xE2}};
static const GUID FLOAT_SAMPLES = {0x00000003, 0x0000, 0x0010, {0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71}};

static HANDLE thread, wake;
static _Atomic bool closing;
static uint32_t speaker_mask;

static IAudioClient *default_device(void) {
    IMMDeviceEnumerator *devices = NULL;
    IMMDevice *device = NULL;
    IAudioClient *client = NULL;
    if (SUCCEEDED(CoCreateInstance(&ENUMERATOR_CLASS, NULL, CLSCTX_ALL, &ENUMERATOR, (void **)&devices))) {
        if (SUCCEEDED(IMMDeviceEnumerator_GetDefaultAudioEndpoint(devices, eRender, eConsole, &device))) {
            IMMDevice_Activate(device, &CLIENT, CLSCTX_ALL, NULL, (void **)&client);
            IMMDevice_Release(device);
        }
        IMMDeviceEnumerator_Release(devices);
    }
    return client;
}

/// Play on one device until it goes away or the speaker is closed.
static void play_on_device(void) {
    IAudioClient *client = default_device();
    if (!client) return;
    IAudioRenderClient *target = NULL;
    WAVEFORMATEXTENSIBLE format = {
        .Format = {.wFormatTag = WAVE_FORMAT_EXTENSIBLE, .nChannels = (WORD)ring_channels, .nSamplesPerSec = ring_rate, .nAvgBytesPerSec = ring_rate * ring_channels * 4,
                   .nBlockAlign = (WORD)(ring_channels * 4), .wBitsPerSample = 32, .cbSize = sizeof(WAVEFORMATEXTENSIBLE) - sizeof(WAVEFORMATEX)},
        .Samples = {.wValidBitsPerSample = 32}, .dwChannelMask = speaker_mask, .SubFormat = FLOAT_SAMPLES
    };
    DWORD flags = AUDCLNT_STREAMFLAGS_EVENTCALLBACK | AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
    UINT32 size = 0;
    if (SUCCEEDED(IAudioClient_Initialize(client, AUDCLNT_SHAREMODE_SHARED, flags, 200000, 0, &format.Format, NULL))
        && SUCCEEDED(IAudioClient_SetEventHandle(client, wake)) && SUCCEEDED(IAudioClient_GetBufferSize(client, &size))
        && SUCCEEDED(IAudioClient_GetService(client, &RENDER_CLIENT, (void **)&target)) && SUCCEEDED(IAudioClient_Start(client))) {
        while (!atomic_load(&closing)) {
            WaitForSingleObject(wake, 100);
            UINT32 waiting = 0;
            BYTE *data = NULL;
            if (FAILED(IAudioClient_GetCurrentPadding(client, &waiting))) break;
            if (size == waiting) continue;
            if (FAILED(IAudioRenderClient_GetBuffer(target, size - waiting, &data))) break;
            take((float *)(void *)data, size - waiting);
            if (FAILED(IAudioRenderClient_ReleaseBuffer(target, size - waiting, 0))) break;
        }
        IAudioClient_Stop(client);
    }
    if (target) IAudioRenderClient_Release(target);
    IAudioClient_Release(client);
}

static DWORD WINAPI play(void *context) {
    (void)context;
    CoInitializeEx(NULL, COINIT_MULTITHREADED);
    SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_TIME_CRITICAL);
    // After a device was unplugged, the next default device takes over
    while (!atomic_load(&closing)) {
        play_on_device();
        if (!atomic_load(&closing)) Sleep(200);
    }
    CoUninitialize();
    return 0;
}

uint32_t adm_speaker_open(uint32_t rate, uint32_t channels, uint32_t mask) {
    adm_speaker_close();
    CoInitializeEx(NULL, COINIT_MULTITHREADED);
    device_channels = 0;
    IAudioClient *client = default_device();
    if (client) {
        WAVEFORMATEX *mix = NULL;
        if (SUCCEEDED(IAudioClient_GetMixFormat(client, &mix))) {
            device_channels = mix->nChannels;
            CoTaskMemFree(mix);
        }
        IAudioClient_Release(client);
    }
    if (!device_channels) return 0;
    uint32_t wanted = channels;
    channels = channels_for(wanted);
    reset(rate, channels);
    speaker_mask = channels == wanted ? mask : 3;
    atomic_store(&closing, false);
    wake = CreateEventW(NULL, FALSE, FALSE, NULL);
    thread = CreateThread(NULL, 0, play, NULL, 0, NULL);
    return thread ? channels : 0;
}

void adm_speaker_run(bool on) { atomic_store(&running, on); }

void adm_speaker_close(void) {
    if (!thread) return;
    atomic_store(&closing, true);
    SetEvent(wake);
    WaitForSingleObject(thread, INFINITE);
    CloseHandle(thread);
    CloseHandle(wake);
    thread = NULL;
}

#else

#include <dlfcn.h>
#include <pthread.h>
#include <time.h>

// ALSA is loaded when it is needed, so that the player also starts without it. PipeWire and PulseAudio have a device for it.
typedef struct snd_pcm pcm_t;
typedef struct snd_pcm_hw_params hw_t;
static struct {
    int (*open)(pcm_t **, const char *, int, int);
    int (*set_params)(pcm_t *, int, int, unsigned, unsigned, int, unsigned);
    long (*write)(pcm_t *, const void *, unsigned long);
    int (*recover)(pcm_t *, int, int);
    int (*close)(pcm_t *);
    int (*hw_malloc)(hw_t **);
    void (*hw_free)(hw_t *);
    int (*hw_any)(pcm_t *, hw_t *);
    int (*hw_channels_max)(const hw_t *, unsigned *);
    int (*set_places)(pcm_t *, const unsigned *);
} alsa;
enum { PLAYBACK = 0, INTERLEAVED = 3, FLOAT_LE = 14 };

static pthread_t thread;
static bool threaded;
static _Atomic bool closing;
static pcm_t *device;
static uint32_t speaker_mask;
/// The device's channels are in ALSA's own order: left, right, rear left, rear right, centre, bass, side left, side right
static bool own_order;

/// Tell the device which loudspeaker each channel is for. Those that cannot be told have an order of their own.
static void place_channels(pcm_t *to) {
    // Loudspeakers in the order of the bits of a WAV file's mask, by their numbers in ALSA
    static const unsigned char NUMBERS[18] = {3, 4, 7, 8, 5, 6, 12, 13, 11, 9, 10, 21, 22, 24, 23, 25, 27, 26};
    unsigned places[1 + MOST_CHANNELS] = {0};
    for (int bit = 0; bit < 18 && places[0] < ring_channels; bit++) if (speaker_mask >> bit & 1) places[++places[0]] = NUMBERS[bit];
    bool told = places[0] == ring_channels && alsa.set_places(to, places) >= 0;
    own_order = !told && (ring_channels == 6 || ring_channels == 8);
}

static bool load_alsa(void) {
    if (alsa.open) return true;
    void *library = dlopen("libasound.so.2", RTLD_NOW);
    if (!library) return false;
    const struct { void *slot; const char *name; } functions[] = {
        {&alsa.set_params, "snd_pcm_set_params"}, {&alsa.write, "snd_pcm_writei"}, {&alsa.recover, "snd_pcm_recover"}, {&alsa.close, "snd_pcm_close"},
        {&alsa.hw_malloc, "snd_pcm_hw_params_malloc"}, {&alsa.hw_free, "snd_pcm_hw_params_free"}, {&alsa.hw_any, "snd_pcm_hw_params_any"},
        {&alsa.hw_channels_max, "snd_pcm_hw_params_get_channels_max"}, {&alsa.set_places, "snd_pcm_set_chmap"}, {&alsa.open, "snd_pcm_open"}
    };
    for (size_t i = 0; i < sizeof functions / sizeof *functions; i++) {
        void *found = dlsym(library, functions[i].name);
        if (!found) {
            alsa.open = NULL;
            return false;
        }
        memcpy(functions[i].slot, &found, sizeof found);
    }
    return true;
}

static void *play(void *context) {
    (void)context;
    static float block[256 * MOST_CHANNELS];
    while (!atomic_load(&closing)) {
        take(block, 256);
        if (own_order) {
            for (float *at = block; at < block + 256 * ring_channels; at += ring_channels) {
                float front[2] = {at[2], at[3]};
                memmove(at + 2, at + 4, sizeof front);
                memcpy(at + 4, front, sizeof front);
            }
        }
        unsigned long done = 0;
        while (done < 256 && !atomic_load(&closing)) {
            long count = alsa.write(device, block + done * ring_channels, 256 - done);
            if (count < 0 && alsa.recover(device, (int)count, 1) < 0) {
                // The device is gone. Another takes over when there is one
                nanosleep(&(struct timespec){.tv_nsec = 200000000}, NULL);
                pcm_t *next = NULL;
                if (alsa.open(&next, "default", PLAYBACK, 0) >= 0 && alsa.set_params(next, FLOAT_LE, INTERLEAVED, ring_channels, ring_rate, 1, 40000) >= 0) {
                    alsa.close(device);
                    device = next;
                    place_channels(device);
                } else if (next) {
                    alsa.close(next);
                }
            }
            if (count > 0) done += (unsigned long)count;
        }
    }
    return NULL;
}

uint32_t adm_speaker_open(uint32_t rate, uint32_t channels, uint32_t mask) {
    adm_speaker_close();
    device_channels = 0;
    if (!load_alsa() || alsa.open(&device, "default", PLAYBACK, 0) < 0) return 0;
    hw_t *hardware = NULL;
    unsigned most = 2;
    if (alsa.hw_malloc(&hardware) >= 0) {
        if (alsa.hw_any(device, hardware) >= 0) alsa.hw_channels_max(hardware, &most);
        alsa.hw_free(hardware);
    }
    // Sound servers take any number and mix it down themselves
    device_channels = most;
    channels = channels_for(channels);
    reset(rate, channels);
    if (alsa.set_params(device, FLOAT_LE, INTERLEAVED, channels, rate, 1, 40000) < 0) {
        channels = 2;
        device_channels = 2;
        reset(rate, channels);
        if (alsa.set_params(device, FLOAT_LE, INTERLEAVED, channels, rate, 1, 40000) < 0) {
            alsa.close(device);
            return 0;
        }
    }
    speaker_mask = mask;
    place_channels(device);
    atomic_store(&closing, false);
    threaded = pthread_create(&thread, NULL, play, NULL) == 0;
    return threaded ? channels : 0;
}

void adm_speaker_run(bool on) { atomic_store(&running, on); }

void adm_speaker_close(void) {
    if (!threaded) return;
    atomic_store(&closing, true);
    pthread_join(thread, NULL);
    alsa.close(device);
    threaded = false;
}

#endif
