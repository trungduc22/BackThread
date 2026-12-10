#import <Foundation/Foundation.h>
#import "BTPcmRing.h"

@interface BTAudioReceiver : NSObject
@property(nonatomic, readonly) BOOL running;
- (void)setConnectedPeerCount:(unsigned)count;
- (BOOL)startPeer:(unsigned)slot packetMs:(int)packetMs primeMs:(int)primeMs ringMs:(int)ringMs error:(NSError **)error;
- (void)receive:(NSData *)data peer:(unsigned)slot;
- (void)setGain:(float)gain muted:(BOOL)muted peer:(unsigned)slot;
- (void)setSpatialRole:(BTSpatialRole)role peer:(unsigned)slot;
- (void)setSyncAdditionalDelayMs:(int)delay enabled:(BOOL)enabled peer:(unsigned)slot;
- (void)playSpatialTingWithFreqHz:(uint32_t)freqHz durationMs:(unsigned)durationMs peer:(unsigned)slot;
- (void)stopPeer:(unsigned)slot;
- (void)setSuspended:(BOOL)suspended;
- (void)setBackgroundKeepAlive:(BOOL)keepAlive;
- (void)stopIfDisconnected;
- (void)stop;
- (NSDictionary *)statistics;
@end
