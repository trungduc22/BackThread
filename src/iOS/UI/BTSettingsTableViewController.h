#import <UIKit/UIKit.h>

NS_ASSUME_NONNULL_BEGIN

@interface BTSettingsTableViewController : UITableViewController
@property(nonatomic, copy, nullable) void (^onScanQrTapped)(void);
@property(nonatomic, copy, nullable) void (^onEnterKeyTapped)(void);
@property(nonatomic, copy, nullable) void (^onFocusPolicySelected)(NSString *policy);
@property(nonatomic, copy, nullable) void (^onQualityCapSelected)(NSString *cap);
@property(nonatomic, copy, nullable) void (^onKeepAwakeChanged)(BOOL keepAwake);
@property(nonatomic, copy, nullable) void (^onSensorPodChanged)(BOOL enabled);
@property(nonatomic, copy, nullable) void (^onClearCacheTapped)(void);
@property(nonatomic, copy, nullable) void (^onClearHistoryTapped)(void);
@property(nonatomic, copy, nullable) void (^onSendFileTapped)(void);
@property(nonatomic, copy, nullable) void (^onSendPhotoTapped)(void);
@property(nonatomic, copy, nullable) void (^onOpenLastDropTapped)(void);

- (instancetype)initWithNativeStyle;
- (void)updateConnectionText:(NSString *)text connected:(BOOL)connected;
- (void)updateDiagnosticsWithConnection:(NSString *)connectionText
                               pcmStats:(NSDictionary *)pcmStats
                          sessionStatus:(NSDictionary *)sessionStatus;
- (void)updateMeshStatus:(NSDictionary *)snapshot;
- (void)setFocusPolicy:(NSString *)policy qualityCap:(NSString *)quality keepAwake:(BOOL)keepAwake;
- (void)showCacheFeedback:(NSString *)text;
@end

NS_ASSUME_NONNULL_END
