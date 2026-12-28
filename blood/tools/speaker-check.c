// Plays silently through the system's sound device and checks that every sample arrives once and in order:
//   cc -std=c23 -Idesktop tools/speaker-check.c -framework AudioToolbox -framework CoreAudio -o /tmp/check && /tmp/check
#include <stdio.h>
#include <unistd.h>

static float expected = 1.0f;
static unsigned long long heard, wrong;
// Looks at what would be played, then silences it
#define SPEAKER_TAP(out, frames, count) \
    do { \
        for (uint32_t i = 0; i < (count); i++) { \
            if ((out)[i * ring_channels] != expected || (out)[i * ring_channels + 1] != -expected) wrong++; \
            expected += 1.0f; \
            heard++; \
        } \
        memset((out), 0, (size_t)(frames) * ring_channels * sizeof(float)); \
    } while (0)
#include "speaker.c"

int main(void) {
    uint32_t channels = adm_speaker_open(48000, 2, 3);
    printf("the device has %u channels, playing %u\n", adm_speaker_device_channels(), channels);
    if (!channels) return 1;
    float block[2048], next = 1.0f;
    adm_speaker_run(true);
    for (int turn = 0; turn < 400; turn++) {
        while (adm_speaker_written() - adm_speaker_played() < 4096) {
            for (int i = 0; i < 1024; i++, next += 1.0f) block[2 * i] = next, block[2 * i + 1] = -next;
            adm_speaker_write(block, 2048);
        }
        usleep(5000);
    }
    adm_speaker_run(false);
    adm_speaker_close();
    printf("%.2f s arrived, %llu samples wrong\n", (double)heard / 48000, wrong);
    return wrong > 0 || heard < 48000;
}
