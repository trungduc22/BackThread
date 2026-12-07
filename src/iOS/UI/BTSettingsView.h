#import <UIKit/UIKit.h>

NS_ASSUME_NONNULL_BEGIN

@interface BTSettingsView : UIView
@property(nonatomic, copy, nullable) void (^onPairTapped)(void);
@property(nonatomic, copy, nullable) void (^onScanQrTapped)(void);
@property(nonatomic, copy, nullable) void (^onCycleFocusPolicy)(void);
@property(nonatomic, copy, nullable) void (^onCycleQualityCap)(void);
@property(nonatomic, copy, nullable) void (^onToggleKeepAwake)(void);
@property(nonatomic, copy, nullable) void (^onEvictCacheTapped)(void);
@property(nonatomic, copy, nullable) void (^onClearHistoryTapped)(void);
@property(nonatomic, copy, nullable) void (^onSensorPodChanged)(BOOL enabled);

- (void)setFocusPolicy:(NSString *)focusPolicy
            qualityCap:(NSString *)qualityCap
             keepAwake:(BOOL)keepAwake;
- (void)updateDiagnosticsWithConnection:(NSString *)connection
                                pcmStats:(NSDictionary *)pcmStats
                          sessionStatus:(NSDictionary *)sessionStatus;
@end

NS_ASSUME_NONNULL_END
