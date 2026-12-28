// Plays samples on the system's sound device. There is one device, one thread that writes to it, and one that plays.
#ifndef ADM_SPEAKER_H
#define ADM_SPEAKER_H

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

/// Open the default device for floating point samples. Plays `channels` channels when the device has as many, and two
/// when it has fewer. Answers how many, or 0 when there is no device. The device starts stopped.
uint32_t adm_speaker_open(uint32_t rate, uint32_t channels, uint32_t mask);
void adm_speaker_close(void);

/// How many channels the device has.
uint32_t adm_speaker_device_channels(void);

/// Samples per channel that can be written now.
uint32_t adm_speaker_room(void);
/// Write interleaved samples. Those there is no room for are left out.
void adm_speaker_write(const float *samples, size_t count);
/// Forget what was written and is not played yet.
void adm_speaker_clear(void);
/// Samples per channel written, and taken by the device, since it was opened.
uint64_t adm_speaker_written(void);
uint64_t adm_speaker_played(void);

void adm_speaker_run(bool on);
/// Loudness from now on. It is reached in 10 ms, without a click.
void adm_speaker_gain(float gain);

#endif
