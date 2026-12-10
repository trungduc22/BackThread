#import "BTAudioReceiver.h"
#import "BTAudioSessionCoordinator.h"
#import <AudioToolbox/AudioToolbox.h>
#import <AVFoundation/AVFoundation.h>
#include <errno.h>
#include <unistd.h>

typedef struct {
    BTMixer mixer;
    atomic_bool running, interrupted;
    atomic_int error;
} BTAudioRenderState;

static void BTOutput(void *ctx, AudioQueueRef queue, AudioQueueBufferRef buffer) {
    BTAudioRenderState *render = ctx;
    if (!atomic_load_explicit(&render->running, memory_order_acquire)) return;
    unsigned frames = bt_mixer_quantum(&render->mixer);
    bt_mixer_render(&render->mixer, buffer->mAudioData, frames);
    buffer->mAudioDataByteSize = frames * 4u;
    OSStatus status = AudioQueueEnqueueBuffer(queue, buffer, 0, NULL);
    if (status != noErr) {
        atomic_store_explicit(&render->error, status, memory_order_relaxed);
        atomic_store_explicit(&render->running, false, memory_order_release);
    }
}

@implementation BTAudioReceiver {
    BTAudioRenderState _render;
    AudioQueueRef _queue;
    NSRecursiveLock *_lifecycle;
    BOOL _sessionActive, _requested, _suspended, _keepAlive, _lockFree;
    unsigned _basePrime[BT_MAX_PEERS], _baseCapacity[BT_MAX_PEERS], _delay[BT_MAX_PEERS];
}

- (instancetype)init {
    if ((self = [super init])) {
        _lockFree = bt_mixer_init(&_render.mixer) && atomic_is_lock_free(&_render.error);
        atomic_init(&_render.running, false);
        atomic_init(&_render.interrupted, false);
        atomic_init(&_render.error, noErr);
        _lifecycle = [NSRecursiveLock new];
        [[NSNotificationCenter defaultCenter] addObserver:self selector:@selector(interruption:)
            name:AVAudioSessionInterruptionNotification object:nil];
        [[NSNotificationCenter defaultCenter] addObserver:self selector:@selector(reset:)
            name:AVAudioSessionMediaServicesWereResetNotification object:nil];
    }
    return self;
}

- (BOOL)running { return atomic_load_explicit(&_render.running, memory_order_acquire); }

- (void)setConnectedPeerCount:(unsigned)count {
    atomic_store_explicit(&_render.mixer.connected, count, memory_order_release);
}

- (void)closeQueue {
    atomic_store_explicit(&_render.running, false, memory_order_release);
    if (_queue) {
        AudioQueueStop(_queue, true);
        AudioQueueDispose(_queue, true);
        _queue = NULL;
    }
    if (_sessionActive) {
        [[BTAudioSessionCoordinator sharedCoordinator] deactivatePcmReceiver];
        _sessionActive = NO;
    }
}

- (BOOL)openQueue:(NSError **)error {
    if (!_lockFree) {
        if (error) *error = [NSError errorWithDomain:NSPOSIXErrorDomain code:ENOTSUP userInfo:nil];
        return NO;
    }
    if (self.running && _queue) return YES;
    [self closeQueue];
    if (![[BTAudioSessionCoordinator sharedCoordinator] activateForPcmReceiver:error]) return NO;
    _sessionActive = YES;
    AudioStreamBasicDescription format = {0};
    format.mSampleRate = 48000;
    format.mFormatID = kAudioFormatLinearPCM;
    format.mFormatFlags = kLinearPCMFormatFlagIsSignedInteger | kLinearPCMFormatFlagIsPacked;
    format.mBytesPerPacket = format.mBytesPerFrame = 4;
    format.mFramesPerPacket = 1;
    format.mChannelsPerFrame = 2;
    format.mBitsPerChannel = 16;
    OSStatus status = AudioQueueNewOutput(&format, BTOutput, &_render, NULL, NULL, 0, &_queue);
    for (unsigned i = 0; status == noErr && i < 3; ++i) {
        AudioQueueBufferRef buffer = NULL;
        status = AudioQueueAllocateBuffer(_queue, BT_MAX_RENDER_FRAMES * 4u, &buffer);
        if (status == noErr) {
            buffer->mAudioDataByteSize = bt_mixer_quantum(&_render.mixer) * 4u;
            memset(buffer->mAudioData, 0, buffer->mAudioDataByteSize);
            status = AudioQueueEnqueueBuffer(_queue, buffer, 0, NULL);
        }
    }
    if (status == noErr) {
        atomic_store_explicit(&_render.running, true, memory_order_release);
        status = AudioQueueStart(_queue, NULL);
    }
    if (status != noErr) {
        [self closeQueue];
        if (error) *error = [NSError errorWithDomain:NSOSStatusErrorDomain code:status userInfo:nil];
    }
    atomic_store_explicit(&_render.error, status, memory_order_relaxed);
    return status == noErr;
}

- (void)configureSlot:(unsigned)slot packet:(unsigned)packet {
    unsigned target = _basePrime[slot] + _delay[slot];
    unsigned capacity = MAX(_baseCapacity[slot], target + packet * 2u);
    bt_mixer_configure(&_render.mixer.peers[slot], packet, target, capacity);
}

- (BOOL)startPeer:(unsigned)slot packetMs:(int)packetMs primeMs:(int)primeMs ringMs:(int)ringMs error:(NSError **)error {
    if (slot >= BT_MAX_PEERS) return NO;
    [_lifecycle lock];
    @try {
        unsigned packet = packetMs == 20 ? 960u : 480u;
        _basePrime[slot] = primeMs >= 10 && primeMs <= 180 ? (unsigned)primeMs * 48u : (packetMs == 20 ? 3360u : 1440u);
        _baseCapacity[slot] = ringMs >= 100 && ringMs <= 850 ? (unsigned)ringMs * 48u : (packetMs == 20 ? 9600u : 4800u);
        [self configureSlot:slot packet:packet];
        BTMixPeer *peer = &_render.mixer.peers[slot];
        atomic_store_explicit(&peer->active, true, memory_order_release);
        if (![self openQueue:error]) {
            atomic_store_explicit(&peer->active, false, memory_order_release);
            return NO;
        }
        _requested = YES;
        return YES;
    } @finally { [_lifecycle unlock]; }
}

- (void)receive:(NSData *)data peer:(unsigned)slot {
    if (self.running) bt_mixer_push(&_render.mixer, slot, data.bytes, data.length);
}

- (void)setGain:(float)gain muted:(BOOL)muted peer:(unsigned)slot {
    if (slot < BT_MAX_PEERS) bt_mixer_gain(&_render.mixer.peers[slot], gain, muted);
}

- (void)setSpatialRole:(BTSpatialRole)role peer:(unsigned)slot {
    if (slot < BT_MAX_PEERS) bt_mixer_set_spatial_role(&_render.mixer.peers[slot], role);
}

- (void)playSpatialTingWithFreqHz:(uint32_t)freqHz durationMs:(unsigned)durationMs peer:(unsigned)slot {
    if (slot >= BT_MAX_PEERS) return;
    if (freqHz < 80u) freqHz = 80u;
    if (freqHz > 4000u) freqHz = 4000u;
    if (durationMs < 80u) durationMs = 80u;
    if (durationMs > 1200u) durationMs = 1200u;

    [_lifecycle lock];
    @try {
        BTMixPeer *peer = &_render.mixer.peers[slot];
        if (!atomic_load_explicit(&peer->active, memory_order_acquire)) {
            if (_basePrime[slot] == 0) _basePrime[slot] = 1440u;
            if (_baseCapacity[slot] < 9600u) _baseCapacity[slot] = 9600u;
            [self configureSlot:slot packet:480u];
            atomic_store_explicit(&peer->active, true, memory_order_release);
        }
        [self openQueue:NULL];
    } @finally { [_lifecycle unlock]; }

    dispatch_async(dispatch_get_global_queue(QOS_CLASS_USER_INITIATED, 0), ^{
        const size_t totalFrames = (size_t)durationMs * 48u;
        const size_t chunkFrames = 480u;
        int16_t pcm[480u * 2u];
        for (size_t offset = 0u; offset < totalFrames; offset += chunkFrames) {
            if (!self.running) break;
            size_t count = totalFrames - offset;
            if (count > chunkFrames) count = chunkFrames;
            bt_spatial_generate_ting_s16(pcm, count, offset, totalFrames, freqHz);
            if (count < chunkFrames) {
                memset(&pcm[count * 2u], 0, (chunkFrames - count) * 4u);
            }
            [self->_lifecycle lock];
            if (self.running) {
                bt_mixer_push(&self->_render.mixer, slot, (const uint8_t *)pcm, chunkFrames * 4u);
            }
            [self->_lifecycle unlock];
            if (offset + chunkFrames < totalFrames) {
                usleep(9000);
            }
        }
    });
}

- (void)setSyncAdditionalDelayMs:(int)delay enabled:(BOOL)enabled peer:(unsigned)slot {
    if (slot >= BT_MAX_PEERS) return;
    [_lifecycle lock];
    unsigned frames = enabled ? (unsigned)MAX(0, MIN(delay, 800)) * 48u : 0u;
    if (enabled && _delay[slot] > 0 && frames > 0) {
        unsigned diff = frames > _delay[slot] ? (frames - _delay[slot]) : (_delay[slot] - frames);
        if (diff <= 192u) { /* <= 4ms jitter wobble: ignore to prevent audible glitches */
            [_lifecycle unlock];
            return;
        }
    }
    if (frames != _delay[slot]) {
        _delay[slot] = frames;
        BTMixPeer *peer = &_render.mixer.peers[slot];
        [self configureSlot:slot packet:atomic_load_explicit(&peer->packet_frames, memory_order_relaxed)];
    }
    [_lifecycle unlock];
}

- (void)stopPeer:(unsigned)slot {
    if (slot >= BT_MAX_PEERS) return;
    [_lifecycle lock];
    BTMixPeer *peer = &_render.mixer.peers[slot];
    atomic_store_explicit(&peer->active, false, memory_order_release);
    bt_mixer_flush(peer);
    [_lifecycle unlock];
}

- (void)updateSuspension {
    atomic_store_explicit(&_render.mixer.suspended,
        _suspended || atomic_load_explicit(&_render.interrupted, memory_order_relaxed), memory_order_release);
    for (unsigned i = 0; i < BT_MAX_PEERS; ++i) bt_mixer_flush(&_render.mixer.peers[i]);
}

- (void)setSuspended:(BOOL)suspended {
    [_lifecycle lock];
    if (_suspended != suspended) {
        _suspended = suspended;
        [self updateSuspension];
    }
    [_lifecycle unlock];
}

- (void)setBackgroundKeepAlive:(BOOL)keepAlive {
    [_lifecycle lock];
    _keepAlive = keepAlive;
    if (keepAlive && !_suspended) {
        [self openQueue:NULL];
    } else if (!keepAlive && !_requested) {
        [self closeQueue];
    }
    [_lifecycle unlock];
}

- (void)stopIfDisconnected {
    [_lifecycle lock];
    if (!_keepAlive && atomic_load_explicit(&_render.mixer.connected, memory_order_acquire) == 0) [self stop];
    [_lifecycle unlock];
}

- (void)stop {
    [_lifecycle lock];
    _requested = NO;
    _keepAlive = NO;
    [self closeQueue];
    for (unsigned i = 0; i < BT_MAX_PEERS; ++i) [self stopPeer:i];
    atomic_store_explicit(&_render.interrupted, false, memory_order_relaxed);
    [self updateSuspension];
    [_lifecycle unlock];
}

- (NSDictionary *)statistics {
    [_lifecycle lock];
    @try {
        size_t buffered = 0, dropped = 0, silence = 0, prime = 0, cap = 0, delay = 0;
        const char *spatialRole = "stereo";
        for (unsigned i = 0; i < BT_MAX_PEERS; ++i) {
            BTMixPeer *p = &_render.mixer.peers[i];
            dropped += atomic_load_explicit(&p->dropped, memory_order_relaxed) * 4u;
            silence += atomic_load_explicit(&p->silence, memory_order_relaxed) * 4u;
            if (!atomic_load_explicit(&p->active, memory_order_relaxed)) continue;
            buffered += bt_mixer_buffered(p) * 4u;
            prime += atomic_load_explicit(&p->target, memory_order_relaxed) * 4u;
            cap += atomic_load_explicit(&p->capacity, memory_order_relaxed) * 4u;
            delay = MAX(delay, _delay[i]);
            spatialRole = bt_spatial_role_name((BTSpatialRole)atomic_load_explicit(&p->spatial_role, memory_order_relaxed));
        }
        UInt32 queueRunning = 0, size = sizeof(queueRunning);
        AudioQueueParameterValue gain = 1.0f;
        OSStatus runningStatus = noErr, gainStatus = noErr;
        if (_queue) {
            runningStatus = AudioQueueGetProperty(_queue, kAudioQueueProperty_IsRunning, &queueRunning, &size);
            gainStatus = AudioQueueGetParameter(_queue, kAudioQueueParam_Volume, &gain);
        }
        AVAudioSession *session = [AVAudioSession sharedInstance];
        NSMutableArray *routes = [NSMutableArray new];
        for (AVAudioSessionPortDescription *port in session.currentRoute.outputs)
            if (port.portType) [routes addObject:port.portType];
        return @{@"bufferedBytes": @(buffered), @"droppedBytes": @(dropped), @"silenceBytes": @(silence),
            @"callbacks": @(atomic_load_explicit(&_render.mixer.callbacks, memory_order_relaxed)),
            @"lastOSStatus": @(atomic_load_explicit(&_render.error, memory_order_relaxed)), @"running": @(self.running),
            @"primed": @(prime > 0 && buffered >= prime), @"packetBytes": @(bt_mixer_quantum(&_render.mixer) * 4u),
            @"interrupted": @(atomic_load_explicit(&_render.interrupted, memory_order_relaxed)),
            @"primeBytes": @(prime), @"ringCapacityBytes": @(cap), @"routeTypes": routes, @"outputVolume": @(session.outputVolume),
            @"hardwareOutputLatencyMs": @(session.outputLatency * 1000.0), @"syncEnabled": @(delay != 0),
            @"syncAdditionalDelayMs": @(delay / 48u), @"queueRunning": @(queueRunning != 0), @"queueGain": @(gain),
            @"queueRunningStatus": @(runningStatus), @"queueGainStatus": @(gainStatus), @"queuePresent": @(_queue != NULL),
            @"hardwareSampleRate": @(session.sampleRate), @"sessionCategory": session.category ?: @"",
            @"sessionMode": session.mode ?: @"", @"otherAudioPlaying": @(session.otherAudioPlaying),
            @"secondaryAudioSilencedHint": @(session.secondaryAudioShouldBeSilencedHint),
            @"spatialRole": @(spatialRole),
            @"inputPeak": @(atomic_load_explicit(&_render.mixer.input_peak, memory_order_relaxed)),
            @"renderPeak": @(atomic_load_explicit(&_render.mixer.render_peak, memory_order_relaxed)),
            @"inputNonzeroSamples": @(atomic_load_explicit(&_render.mixer.input_nonzero, memory_order_relaxed)),
            @"renderNonzeroSamples": @(atomic_load_explicit(&_render.mixer.render_nonzero, memory_order_relaxed))};
    } @finally { [_lifecycle unlock]; }
}

- (void)interruption:(NSNotification *)notification {
    [_lifecycle lock];
    @try {
        if (!_requested || !_queue) return;
        OSStatus status = noErr;
        if ([notification.userInfo[AVAudioSessionInterruptionTypeKey] unsignedIntegerValue] == AVAudioSessionInterruptionTypeBegan) {
            atomic_store_explicit(&_render.interrupted, true, memory_order_relaxed);
            [self updateSuspension];
            status = AudioQueuePause(_queue);
        } else if ([notification.userInfo[AVAudioSessionInterruptionOptionKey] unsignedIntegerValue] & AVAudioSessionInterruptionOptionShouldResume) {
            status = [[BTAudioSessionCoordinator sharedCoordinator] reactivateIfNeeded:NULL] ? AudioQueueStart(_queue, NULL) : -1;
            atomic_store_explicit(&_render.interrupted, status != noErr, memory_order_relaxed);
            [self updateSuspension];
        }
        atomic_store_explicit(&_render.error, status, memory_order_relaxed);
        if (status != noErr) atomic_store_explicit(&_render.running, false, memory_order_release);
    } @finally { [_lifecycle unlock]; }
}

- (void)reset:(NSNotification *)notification {
    (void)notification;
    [_lifecycle lock];
    @try {
        if (_requested) {
            [self closeQueue];
            atomic_store_explicit(&_render.interrupted, false, memory_order_relaxed);
            [self updateSuspension];
            [self openQueue:NULL];
        }
    } @finally { [_lifecycle unlock]; }
}

- (void)dealloc {
    [[NSNotificationCenter defaultCenter] removeObserver:self];
    [self stop];
}
@end
