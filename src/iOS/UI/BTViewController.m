#import "BTViewController.h"
#import "BTTheme.h"
#import "BTCompanionSurfaceView.h"
#import "BTFloatingMediaDock.h"
#import "BTVideoSurfaceView.h"
#import "BTNowPlayingView.h"
#import "BTQuickActionsView.h"
#import "BTSettingsTableViewController.h"
#import "BTActivityTableViewController.h"
#import "BTNotificationOverlayView.h"
#import "../Agent/BTAgent.h"
#import "../AudioReceiver/BTAudioReceiver.h"
#import "../AudioReceiver/BTAudioSessionCoordinator.h"
#import "../Media/BTDirectMediaPlayer.h"
#import "../Media/BTBufferedMediaEngine.h"
#import "../Media/BTYouTubeEmbedController.h"
#import "../Transport/BTWifiClient.h"
#import "../Transport/BTClipboardSync.h"
#import "../Transport/BTFileDropManager.h"
#import <AVFoundation/AVFoundation.h>
#import <AVKit/AVKit.h>
#import <AudioToolbox/AudioToolbox.h>
#import <UserNotifications/UserNotifications.h>

@interface BTNativeVideoViewController : AVPlayerViewController
@property(nonatomic, copy, nullable) void (^onDismissed)(void);
@end

@implementation BTNativeVideoViewController
- (void)viewDidDisappear:(BOOL)animated {
    [super viewDidDisappear:animated];
    if (self.isBeingDismissed || self.presentingViewController == nil) {
        if (self.onDismissed) {
            void (^cb)(void) = self.onDismissed;
            self.onDismissed = nil;
            cb();
        }
    }
}
@end

#pragma mark - Native QR Scanner Modal

@interface BTQrScannerViewController : UIViewController <AVCaptureMetadataOutputObjectsDelegate>
@property(nonatomic, copy) void (^onCodeScanned)(NSString *value);
@end

@implementation BTQrScannerViewController {
    AVCaptureSession *_session;
    AVCaptureVideoPreviewLayer *_previewLayer;
    BOOL _delivered;
}

- (void)viewDidLoad {
    [super viewDidLoad];
    self.title = @"Scan Pairing QR";
    self.view.backgroundColor = [BTTheme canvasColor];
    self.navigationItem.leftBarButtonItem = [[UIBarButtonItem alloc] initWithBarButtonSystemItem:UIBarButtonSystemItemCancel
                                                                                           target:self
                                                                                           action:@selector(cancelTapped)];

    UILabel *hint = [BTTheme labelWithSize:14 weight:UIFontWeightSemibold color:[BTTheme textPrimary]];
    hint.text = @"Point camera at the BackThread PC pairing QR code";
    hint.textAlignment = NSTextAlignmentCenter;
    hint.numberOfLines = 2;
    hint.translatesAutoresizingMaskIntoConstraints = NO;
    [self.view addSubview:hint];

    [NSLayoutConstraint activateConstraints:@[
        [hint.topAnchor constraintEqualToAnchor:self.view.safeAreaLayoutGuide.topAnchor constant:16],
        [hint.leadingAnchor constraintEqualToAnchor:self.view.safeAreaLayoutGuide.leadingAnchor constant:16],
        [hint.trailingAnchor constraintEqualToAnchor:self.view.safeAreaLayoutGuide.trailingAnchor constant:-16]
    ]];

    AVCaptureDevice *device = [AVCaptureDevice defaultDeviceWithMediaType:AVMediaTypeVideo];
    if (!device) {
        hint.text = @"Camera unavailable on this device";
        return;
    }
    NSError *err = nil;
    AVCaptureDeviceInput *input = [AVCaptureDeviceInput deviceInputWithDevice:device error:&err];
    if (!input) {
        hint.text = err.localizedDescription ?: @"Cannot access camera";
        return;
    }

    _session = [AVCaptureSession new];
    if ([_session canAddInput:input]) [_session addInput:input];
    AVCaptureMetadataOutput *output = [AVCaptureMetadataOutput new];
    if ([_session canAddOutput:output]) {
        [_session addOutput:output];
        [output setMetadataObjectsDelegate:self queue:dispatch_get_main_queue()];
        if ([output.availableMetadataObjectTypes containsObject:AVMetadataObjectTypeQRCode]) {
            output.metadataObjectTypes = @[AVMetadataObjectTypeQRCode];
        }
    }

    _previewLayer = [AVCaptureVideoPreviewLayer layerWithSession:_session];
    _previewLayer.videoGravity = AVLayerVideoGravityResizeAspectFill;
    _previewLayer.frame = self.view.bounds;
    [self.view.layer insertSublayer:_previewLayer atIndex:0];
}

- (void)viewDidLayoutSubviews {
    [super viewDidLayoutSubviews];
    _previewLayer.frame = self.view.bounds;
}

- (void)viewDidAppear:(BOOL)animated {
    [super viewDidAppear:animated];
    if (_session && !_session.running) {
        AVCaptureSession *session = _session;
        dispatch_async(dispatch_get_global_queue(QOS_CLASS_USER_INITIATED, 0), ^{
            [session startRunning];
        });
    }
}

- (void)viewWillDisappear:(BOOL)animated {
    [super viewWillDisappear:animated];
    if (_session.running) {
        AVCaptureSession *session = _session;
        dispatch_async(dispatch_get_global_queue(QOS_CLASS_USER_INITIATED, 0), ^{
            [session stopRunning];
        });
    }
}

- (void)cancelTapped {
    [self dismissViewControllerAnimated:YES completion:nil];
}

- (void)captureOutput:(AVCaptureOutput *)output didOutputMetadataObjects:(NSArray<__kindof AVMetadataObject *> *)metadataObjects fromConnection:(AVCaptureConnection *)connection {
    (void)output; (void)connection;
    if (_delivered) return;
    for (AVMetadataObject *obj in metadataObjects) {
        if ([obj isKindOfClass:AVMetadataMachineReadableCodeObject.class]) {
            NSString *val = ((AVMetadataMachineReadableCodeObject *)obj).stringValue;
            if (val.length && [[val lowercaseString] hasPrefix:@"backthread://pair"]) {
                _delivered = YES;
                [_session stopRunning];
                void (^cb)(NSString *) = self.onCodeScanned;
                [self dismissViewControllerAnimated:YES completion:^{
                    if (cb) cb(val);
                }];
                return;
            }
        }
    }
}

@end

#pragma mark - Media & Actions Tab Host ViewControllers

@interface BTMediaHostViewController : UIViewController
@property(nonatomic, readonly) BTNowPlayingView *nowPlayingView;
@property(nonatomic, readonly) BTVideoSurfaceView *videoSurfaceView;
@property(nonatomic, readonly) UIView *embedHostView;
@property(nonatomic, readonly) UIView *statusDot;
@property(nonatomic, readonly) UILabel *connectionLabel;
@property(nonatomic, copy, nullable) void (^onStatusPillTapped)(void);
@property(nonatomic) BOOL fullscreenVideo;
- (void)setStatusPillDimmed:(BOOL)dimmed duration:(NSTimeInterval)duration;
@end

@implementation BTMediaHostViewController {
    UIView *_floatingStatusPill;
    NSArray<NSLayoutConstraint *> *_compactVideoConstraints;
    NSArray<NSLayoutConstraint *> *_fullscreenVideoConstraints;
}

- (void)viewDidLoad {
    [super viewDidLoad];
    self.view.backgroundColor = [BTTheme canvasColor];

    _nowPlayingView = [BTNowPlayingView new];
    _nowPlayingView.translatesAutoresizingMaskIntoConstraints = NO;
    [self.view addSubview:_nowPlayingView];
    [NSLayoutConstraint activateConstraints:@[
        [_nowPlayingView.leadingAnchor constraintEqualToAnchor:self.view.leadingAnchor],
        [_nowPlayingView.trailingAnchor constraintEqualToAnchor:self.view.trailingAnchor],
        [_nowPlayingView.topAnchor constraintEqualToAnchor:self.view.topAnchor],
        [_nowPlayingView.bottomAnchor constraintEqualToAnchor:self.view.bottomAnchor]
    ]];

    _embedHostView = [UIView new];
    _embedHostView.hidden = YES;
    _embedHostView.translatesAutoresizingMaskIntoConstraints = NO;
    [self.view addSubview:_embedHostView];
    [NSLayoutConstraint activateConstraints:@[
        [_embedHostView.leadingAnchor constraintEqualToAnchor:self.view.leadingAnchor],
        [_embedHostView.trailingAnchor constraintEqualToAnchor:self.view.trailingAnchor],
        [_embedHostView.topAnchor constraintEqualToAnchor:self.view.topAnchor],
        [_embedHostView.bottomAnchor constraintEqualToAnchor:self.view.bottomAnchor]
    ]];

    _videoSurfaceView = [BTVideoSurfaceView new];
    _videoSurfaceView.hidden = YES;
    _videoSurfaceView.translatesAutoresizingMaskIntoConstraints = NO;
    [self.view addSubview:_videoSurfaceView];

    UIView *slot = _nowPlayingView.videoSlotView;
    _compactVideoConstraints = @[
        [_videoSurfaceView.leadingAnchor constraintEqualToAnchor:slot.leadingAnchor],
        [_videoSurfaceView.trailingAnchor constraintEqualToAnchor:slot.trailingAnchor],
        [_videoSurfaceView.topAnchor constraintEqualToAnchor:slot.topAnchor],
        [_videoSurfaceView.bottomAnchor constraintEqualToAnchor:slot.bottomAnchor]
    ];
    _fullscreenVideoConstraints = @[
        [_videoSurfaceView.leadingAnchor constraintEqualToAnchor:self.view.leadingAnchor],
        [_videoSurfaceView.trailingAnchor constraintEqualToAnchor:self.view.trailingAnchor],
        [_videoSurfaceView.topAnchor constraintEqualToAnchor:self.view.topAnchor],
        [_videoSurfaceView.bottomAnchor constraintEqualToAnchor:self.view.bottomAnchor]
    ];

    /* Subtle translucent connection indicator pill top-left on Now Playing (tapping opens native Settings tab) */
    _floatingStatusPill = [UIView new];
    _floatingStatusPill.backgroundColor = [UIColor clearColor];
    _floatingStatusPill.layer.cornerRadius = 14.0;
    _floatingStatusPill.clipsToBounds = YES;
    _floatingStatusPill.translatesAutoresizingMaskIntoConstraints = NO;
    UIView *pillBlur = [BTTheme nativeBlurBackgroundWithCornerRadius:14.0 darker:YES];
    pillBlur.translatesAutoresizingMaskIntoConstraints = NO;
    [_floatingStatusPill addSubview:pillBlur];
    UITapGestureRecognizer *tap = [[UITapGestureRecognizer alloc] initWithTarget:self action:@selector(statusPillTapped)];
    [_floatingStatusPill addGestureRecognizer:tap];
    [self.view addSubview:_floatingStatusPill];

    _statusDot = [UIView new];
    _statusDot.backgroundColor = [[BTTheme accentAmber] colorWithAlphaComponent:0.85];
    _statusDot.layer.cornerRadius = 3.5;
    _statusDot.translatesAutoresizingMaskIntoConstraints = NO;

    _connectionLabel = [BTTheme labelWithSize:11.5 weight:UIFontWeightMedium color:[UIColor colorWithWhite:1.0 alpha:0.90]];
    _connectionLabel.text = @"Chờ kết nối";
    _connectionLabel.translatesAutoresizingMaskIntoConstraints = NO;
    [_floatingStatusPill addSubview:_statusDot];
    [_floatingStatusPill addSubview:_connectionLabel];

    UILayoutGuide *safe = self.view.safeAreaLayoutGuide;
    [NSLayoutConstraint activateConstraints:@[
        [_floatingStatusPill.leadingAnchor constraintEqualToAnchor:safe.leadingAnchor constant:12],
        [_floatingStatusPill.topAnchor constraintEqualToAnchor:safe.topAnchor constant:8],
        [_floatingStatusPill.heightAnchor constraintEqualToConstant:28],
        [_floatingStatusPill.trailingAnchor constraintLessThanOrEqualToAnchor:safe.trailingAnchor constant:-12],
        [pillBlur.leadingAnchor constraintEqualToAnchor:_floatingStatusPill.leadingAnchor],
        [pillBlur.trailingAnchor constraintEqualToAnchor:_floatingStatusPill.trailingAnchor],
        [pillBlur.topAnchor constraintEqualToAnchor:_floatingStatusPill.topAnchor],
        [pillBlur.bottomAnchor constraintEqualToAnchor:_floatingStatusPill.bottomAnchor],
        [_statusDot.leadingAnchor constraintEqualToAnchor:_floatingStatusPill.leadingAnchor constant:10],
        [_statusDot.centerYAnchor constraintEqualToAnchor:_floatingStatusPill.centerYAnchor],
        [_statusDot.widthAnchor constraintEqualToConstant:7],
        [_statusDot.heightAnchor constraintEqualToConstant:7],
        [_connectionLabel.leadingAnchor constraintEqualToAnchor:_statusDot.trailingAnchor constant:6],
        [_connectionLabel.trailingAnchor constraintEqualToAnchor:_floatingStatusPill.trailingAnchor constant:-10],
        [_connectionLabel.centerYAnchor constraintEqualToAnchor:_floatingStatusPill.centerYAnchor]
    ]];
}

- (void)viewWillAppear:(BOOL)animated {
    [super viewWillAppear:animated];
    [self.navigationController setNavigationBarHidden:YES animated:animated];
}

- (void)statusPillTapped {
    if (self.onStatusPillTapped) self.onStatusPillTapped();
}

- (void)setStatusPillDimmed:(BOOL)dimmed duration:(NSTimeInterval)duration {
    float target = dimmed ? 0.65f : 1.0f;
    CALayer *layer = _floatingStatusPill.layer;
    if (duration <= 0.0) {
        [layer removeAnimationForKey:@"btPillOpacity"];
        layer.opacity = target;
        return;
    }
    float from = layer.presentationLayer ? ((CALayer *)layer.presentationLayer).opacity : layer.opacity;
    CABasicAnimation *anim = [CABasicAnimation animationWithKeyPath:@"opacity"];
    anim.fromValue = @(from);
    anim.toValue = @(target);
    anim.duration = duration;
    anim.timingFunction = [CAMediaTimingFunction functionWithName:(dimmed ? kCAMediaTimingFunctionEaseInEaseOut : kCAMediaTimingFunctionEaseOut)];
    [CATransaction begin];
    [CATransaction setDisableActions:YES];
    layer.opacity = target;
    [CATransaction commit];
    [layer removeAnimationForKey:@"btPillOpacity"];
    [layer addAnimation:anim forKey:@"btPillOpacity"];
}

- (void)updateVideoFullscreen:(BOOL)fullscreen ambient:(BOOL)ambient showCompact:(BOOL)showCompact {
    self.fullscreenVideo = fullscreen;
    [NSLayoutConstraint deactivateConstraints:_compactVideoConstraints];
    [NSLayoutConstraint deactivateConstraints:_fullscreenVideoConstraints];

    if (fullscreen) {
        [NSLayoutConstraint activateConstraints:_fullscreenVideoConstraints];
        _videoSurfaceView.presentationMode = ambient ? BTVideoPresentationAmbient : BTVideoPresentationFocus;
        _videoSurfaceView.hidden = NO;
        _floatingStatusPill.hidden = YES;
        [self.view bringSubviewToFront:_videoSurfaceView];
    } else if (showCompact) {
        [NSLayoutConstraint activateConstraints:_compactVideoConstraints];
        _videoSurfaceView.presentationMode = BTVideoPresentationCompact;
        _videoSurfaceView.hidden = NO;
        _floatingStatusPill.hidden = NO;
        [self.view bringSubviewToFront:_videoSurfaceView];
        [self.view bringSubviewToFront:_floatingStatusPill];
    } else {
        _videoSurfaceView.hidden = YES;
        _floatingStatusPill.hidden = NO;
        [self.view bringSubviewToFront:_floatingStatusPill];
    }

    if (!_embedHostView.hidden) {
        [self.view bringSubviewToFront:_embedHostView];
    }
}

@end

@interface BTCompanionHostViewController : UIViewController
@property(nonatomic, readonly) BTCompanionSurfaceView *companionView;
@end

@implementation BTCompanionHostViewController

- (void)viewDidLoad {
    [super viewDidLoad];
    self.title = @"Companion";
    self.view.backgroundColor = [BTTheme canvasColor];
    self.edgesForExtendedLayout = UIRectEdgeNone;

    _companionView = [BTCompanionSurfaceView new];
    _companionView.translatesAutoresizingMaskIntoConstraints = NO;
    [self.view addSubview:_companionView];

    UILayoutGuide *safe = self.view.safeAreaLayoutGuide;
    [NSLayoutConstraint activateConstraints:@[
        [_companionView.leadingAnchor constraintEqualToAnchor:safe.leadingAnchor],
        [_companionView.trailingAnchor constraintEqualToAnchor:safe.trailingAnchor],
        [_companionView.topAnchor constraintEqualToAnchor:safe.topAnchor],
        [_companionView.bottomAnchor constraintEqualToAnchor:safe.bottomAnchor]
    ]];
}

@end

@interface BTActionsHostViewController : UIViewController
@property(nonatomic, readonly) BTQuickActionsView *quickActionsView;
@end

@implementation BTActionsHostViewController

- (void)viewDidLoad {
    [super viewDidLoad];
    self.title = @"Actions";
    self.view.backgroundColor = [BTTheme canvasColor];
    self.edgesForExtendedLayout = UIRectEdgeNone;

    _quickActionsView = [BTQuickActionsView new];
    _quickActionsView.translatesAutoresizingMaskIntoConstraints = NO;
    [self.view addSubview:_quickActionsView];

    UILayoutGuide *safe = self.view.safeAreaLayoutGuide;
    [NSLayoutConstraint activateConstraints:@[
        [_quickActionsView.leadingAnchor constraintEqualToAnchor:safe.leadingAnchor],
        [_quickActionsView.trailingAnchor constraintEqualToAnchor:safe.trailingAnchor],
        [_quickActionsView.topAnchor constraintEqualToAnchor:safe.topAnchor],
        [_quickActionsView.bottomAnchor constraintEqualToAnchor:safe.bottomAnchor]
    ]];
}

@end

#pragma mark - BTViewController (Native UITabBarController Shell)

typedef NS_ENUM(NSInteger, BTTabIndex) {
    BTTabMedia = 0,
    BTTabCompanion = 1,
    BTTabActions = 2,
    BTTabActivity = 3,
    BTTabSettings = 4
};

static NSString *BTSafeStr(id val, NSString *fallback) {
    return [val isKindOfClass:NSString.class] ? val : fallback;
}

static UIColor *BTSubtleConnectedDotColor(void) {
    return [BTTheme accentGreen];
}

@interface BTViewController () <UNUserNotificationCenterDelegate, UITabBarControllerDelegate, UIDocumentPickerDelegate, UIImagePickerControllerDelegate, UINavigationControllerDelegate>
@end

@implementation BTViewController {
    BTMediaHostViewController *_mediaVC;
    BTCompanionHostViewController *_companionVC;
    BTActionsHostViewController *_actionsVC;
    BTActivityTableViewController *_activityVC;
    BTSettingsTableViewController *_settingsVC;
    UIView *_companionOverlayView;
    BTCompanionSurfaceView *_overlayCompanionView;
    BTFloatingMediaDock *_floatingMediaDock;
    NSString *_lastCompanionSignature;
    NSString *_dismissedOverlaySignature;
    BTNotificationOverlayView *_notificationOverlay;
    BOOL _continuityCameraMode;

    BTDirectMediaPlayer *_directPlayer;
    BTYouTubeEmbedController *_embedController;
    BTNativeVideoViewController *_nativeVideoVC;
    BOOL _dismissingVideoProgrammatically;

    BOOL _fullscreenVideo;
    BOOL _ambientDimmed;
    BOOL _usbConnected;
    NSString *_connectionText;
    NSString *_focusPolicy;
    NSString *_qualityCap;
    BOOL _keepAwake;
    NSDictionary *_latestHostMediaState;
    NSDictionary *_latestPlayerSnapshot;
    NSDictionary *_latestJob;
    NSArray<NSDictionary *> *_actions;
    NSMutableArray<NSDictionary *> *_events;
    NSString *_embedSessionId;
    uint64_t _embedGeneration;
    NSUInteger _memoryWarningGeneration;
    NSString *_autoEnteredSessionId;
    NSTimer *_telemetryPollTimer;
    NSUInteger _healthTickCounter;
}

- (void)dealloc {
    [_telemetryPollTimer invalidate];
}

- (void)setAgent:(BTAgent *)agent {
    _agent = agent;
    if (!agent) return;
    if (self.isViewLoaded) {
        [self bindAgent:agent];
    }
}

- (void)bindAgent:(BTAgent *)agent {
    if (!agent) return;
    __weak typeof(self) weakSelf = self;
    if (!_directPlayer) {
        _directPlayer = [[BTDirectMediaPlayer alloc] initWithAgent:agent];
        _directPlayer.stateUpdated = ^(NSDictionary *snapshot) {
            dispatch_async(dispatch_get_main_queue(), ^{
                [weakSelf handleDirectPlayerSnapshot:snapshot];
            });
        };
    }

    BTDirectMediaPlayer *playerRef = _directPlayer;
    agent.mediaSyncProvider = ^NSDictionary *(NSDictionary *hostSync) {
        (void)hostSync;
        return [playerRef syncSnapshot];
    };

    BTBufferedMediaEngine *bufferedRef = _directPlayer.bufferedEngine;
    agent.bufferedChunkReceived = ^(NSString *streamId, uint64_t offset, NSData *bytes) {
        [bufferedRef ingestChunkForStreamId:streamId offset:offset bytes:bytes];
    };

    agent.portalFrameReceived = ^(uint16_t portalId, uint16_t width, uint16_t height, NSData *jpegData) {
        (void)portalId;
        BTViewController *strong = weakSelf;
        if (!strong) return;
        if (strong->_companionVC.companionView) {
            [strong->_companionVC.companionView updatePortalJpegData:jpegData width:width height:height];
        }
        if (strong->_overlayCompanionView) {
            [strong->_overlayCompanionView updatePortalJpegData:jpegData width:width height:height];
        }
    };

    if (_mediaVC.nowPlayingView) {
        [_mediaVC.nowPlayingView updateVolume:[agent currentVolume]];
    }
    if (agent.clipboardSync) {
        NSArray<NSDictionary *> *hist = [agent.clipboardSync historySnapshot];
        [_companionVC.companionView updateClipboardHistory:hist];
        [_overlayCompanionView updateClipboardHistory:hist];
    }
    [self refreshFloatingMediaDock];
}

- (void)viewDidLoad {
    [super viewDidLoad];
    self.delegate = self;
    self.view.backgroundColor = [BTTheme canvasColor];
    [BTTheme applyNativeBarAppearanceToTabBar:self.tabBar];

    [UIDevice currentDevice].batteryMonitoringEnabled = YES;
    _events = [NSMutableArray new];
    _actions = @[];
    _latestHostMediaState = @{};
    _latestPlayerSnapshot = @{@"independentActive": @NO};
    _connectionText = @"Waiting for USB or Wi-Fi host";
    _focusPolicy = @"Auto";
    _qualityCap = @"auto";
    _keepAwake = YES;

    [self setupNativeTabs];
    [self setupCompanionOverlay];
    [self setupNotificationOverlay];
    [self setupNativeNotifications];
    [self loadNotificationHistory];

    if (_agent) {
        [self bindAgent:_agent];
    }

    self.selectedIndex = BTTabMedia;
    [self updateTabBarVisibilityForSize:self.view.bounds.size];
    [self updateVideoPresentation];

    __weak typeof(self) weakSelf = self;
    _telemetryPollTimer = [NSTimer scheduledTimerWithTimeInterval:2.0 repeats:YES block:^(NSTimer *timer) {
        (void)timer;
        [weakSelf refreshAuxiliaryDiagnostics];
        BTViewController *strong = weakSelf;
        if (strong && (++strong->_healthTickCounter % 15 == 0)) {
            [strong reportPhoneHealth];
        }
    }];
}

- (UINavigationController *)wrappedTabController:(UIViewController *)root
                                           title:(NSString *)title
                                      symbolName:(NSString *)symbolName
                                             tag:(NSInteger)tag {
    root.title = title;
    UINavigationController *nav = [[UINavigationController alloc] initWithRootViewController:root];
    [BTTheme applyNativeBarAppearanceToNavigationBar:nav.navigationBar];
    UITabBarItem *item = [[UITabBarItem alloc] initWithTitle:title
                                                       image:[BTTheme tabIconNamed:symbolName selected:NO]
                                               selectedImage:[BTTheme tabIconNamed:symbolName selected:YES]];
    item.tag = tag;
    nav.tabBarItem = item;
    return nav;
}

- (void)setupNativeTabs {
    __weak typeof(self) weakSelf = self;

    _mediaVC = [BTMediaHostViewController new];
    [_mediaVC loadViewIfNeeded];
    _mediaVC.onStatusPillTapped = ^{
        weakSelf.selectedIndex = BTTabSettings;
    };

    BTNowPlayingView *np = _mediaVC.nowPlayingView;
    np.onPlayPauseTapped = ^{ [weakSelf handlePlayPause]; };
    np.onPreviousTapped = ^{ [weakSelf sendWindowsMediaCommand:@"previous" seconds:0]; };
    np.onNextTapped = ^{ [weakSelf sendWindowsMediaCommand:@"next" seconds:0]; };
    np.onSeekCommitted = ^(double seconds) { [weakSelf handleSeek:seconds]; };
    np.onReturnToWindowsTapped = ^{ [weakSelf handleReturnToWindows]; };
    np.onOpenVideoFocusTapped = ^{ [weakSelf presentNativeVideoPlayer]; };
    np.onOpenSettingsTapped = ^{ weakSelf.selectedIndex = BTTabSettings; };
    np.onVolumeChanged = ^(float value) {
        BTViewController *strong = weakSelf;
        if (!strong) return;
        [strong.agent setPhoneVolume:value];
        if (strong->_directPlayer.independentActive) {
            [strong->_directPlayer applyAudioFocusMute:(value <= 0.001f) volume:value];
        }
        [strong refreshFloatingMediaDock];
    };
    np.onIdleDimChanged = ^(BOOL dimmed, NSTimeInterval duration) {
        BTViewController *strong = weakSelf;
        if (strong) [strong->_mediaVC setStatusPillDimmed:dimmed duration:duration];
    };
    np.onOffloadToPhoneTapped = ^{
        BTViewController *strong = weakSelf;
        if (!strong) return;
        [strong.agent sendMediaMessage:@"media.offload.request" body:@{}];
    };

    BTVideoSurfaceView *vs = _mediaVC.videoSurfaceView;
    vs.onPlayPauseTapped = ^{ [weakSelf handlePlayPause]; };
    vs.onSeekCommitted = ^(double seconds) { [weakSelf handleSeek:seconds]; };
    vs.onReturnToWindowsTapped = ^{ [weakSelf handleReturnToWindows]; };
    vs.onExpandFocusTapped = ^{ [weakSelf setVideoFullscreen:YES ambient:NO]; };
    vs.onCloseFocusTapped = ^{ [weakSelf setVideoFullscreen:NO ambient:NO]; };
    vs.onAmbientToggleTapped = ^{
        BTViewController *strong = weakSelf;
        if (!strong) return;
        [strong setVideoFullscreen:YES ambient:!strong->_ambientDimmed];
    };

    _companionVC = [BTCompanionHostViewController new];
    [_companionVC loadViewIfNeeded];
    _companionVC.navigationItem.largeTitleDisplayMode = UINavigationItemLargeTitleDisplayModeNever;
    [self configureCompanionSurfaceView:_companionVC.companionView];

    _actionsVC = [BTActionsHostViewController new];
    [_actionsVC loadViewIfNeeded];
    _actionsVC.navigationItem.largeTitleDisplayMode = UINavigationItemLargeTitleDisplayModeAlways;
    _actionsVC.quickActionsView.onActionInvoked = ^(NSString *actionId) {
        [weakSelf invokeQuickAction:actionId];
    };
    _actionsVC.quickActionsView.onDeckTileInvoked = ^(NSString *tileId) {
        [weakSelf.agent command:@"deck.invoke" body:@{@"tileId": tileId ?: @""}];
    };
    _actionsVC.quickActionsView.onDeckProfileSelected = ^(NSString *profileId) {
        [weakSelf.agent command:@"deck.profile.set" body:@{@"profileId": profileId ?: @""}];
    };

    _activityVC = [[BTActivityTableViewController alloc] initWithNativeStyle];
    _activityVC.onCancelJobTapped = ^(NSString *jobId) {
        [weakSelf.agent command:@"job.cancel" body:@{@"jobId": jobId}];
    };
    _activityVC.onClearHistoryTapped = ^{
        [weakSelf clearNotificationHistory];
    };
    _activityVC.onDeleteEventTapped = ^(NSString *eventId) {
        [weakSelf deleteNotificationWithId:eventId];
    };
    _activityVC.onReplayEventTapped = ^(NSDictionary *event) {
        [weakSelf openNotificationDetail:event];
    };

    _settingsVC = [[BTSettingsTableViewController alloc] initWithNativeStyle];
    _settingsVC.onScanQrTapped = ^{ [weakSelf scanQrCode]; };
    _settingsVC.onEnterKeyTapped = ^{ [weakSelf pair]; };
    _settingsVC.onFocusPolicySelected = ^(NSString *policy) { [weakSelf applyLocalFocusPolicy:policy]; };
    _settingsVC.onQualityCapSelected = ^(NSString *cap) { [weakSelf applyQualityCap:cap]; };
    _settingsVC.onKeepAwakeChanged = ^(BOOL awake) { [weakSelf applyKeepAwake:awake]; };
    _settingsVC.onSensorPodChanged = ^(BOOL enabled) { weakSelf.agent.sensorPodEnabled = enabled; };
    _settingsVC.onClearCacheTapped = ^{
        BTViewController *strong = weakSelf;
        if (strong) [strong->_directPlayer handleMemoryPressure];
    };
    _settingsVC.onClearHistoryTapped = ^{ [weakSelf clearNotificationHistory]; };
    _settingsVC.onSendFileTapped = ^{ [weakSelf presentSendFilePicker]; };
    _settingsVC.onSendPhotoTapped = ^{ [weakSelf presentSendPhotoPicker]; };
    _settingsVC.onOpenLastDropTapped = ^{ [weakSelf shareLastReceivedDrop]; };

    self.viewControllers = @[
        [self wrappedTabController:_mediaVC title:@"Media" symbolName:@"media" tag:BTTabMedia],
        [self wrappedTabController:_companionVC title:@"Companion" symbolName:@"companion" tag:BTTabCompanion],
        [self wrappedTabController:_actionsVC title:@"Actions" symbolName:@"actions" tag:BTTabActions],
        [self wrappedTabController:_activityVC title:@"Activity" symbolName:@"activity" tag:BTTabActivity],
        [self wrappedTabController:_settingsVC title:@"Settings" symbolName:@"settings" tag:BTTabSettings]
    ];
}

- (void)configureCompanionSurfaceView:(BTCompanionSurfaceView *)cv {
    __weak typeof(self) weakSelf = self;
    cv.onSurfaceEvent = ^(NSString *profileId, NSString *widgetId, NSString *action, NSNumber * _Nullable slotIndex, NSNumber * _Nullable value, NSString * _Nullable payload) {
        NSMutableDictionary *ev = [@{
            @"deviceId": @"iphone",
            @"profileId": profileId ?: @"default",
            @"widgetId": widgetId ?: @"",
            @"action": action ?: @"tap",
            @"timestampMs": @((int64_t)(NSDate.date.timeIntervalSince1970 * 1000.0))
        } mutableCopy];
        if (slotIndex) ev[@"slotIndex"] = slotIndex;
        if (value) ev[@"value"] = value;
        if (payload) ev[@"payload"] = payload;
        [weakSelf.agent sendControlMessage:@"companion.surface.event" body:ev channel:1];
    };
    cv.onPortalTouch = ^(NSString *windowId, NSString *kind, double normX, double normY, double deltaY) {
        [weakSelf.agent sendControlMessage:@"companion.portal.touch" body:@{
            @"windowId": windowId ?: @"",
            @"kind": kind ?: @"tap",
            @"normX": @(normX),
            @"normY": @(normY),
            @"deltaY": @(deltaY)
        } channel:1];
    };
    cv.onCameraTapped = ^{ [weakSelf presentContinuityCamera]; };
    cv.onClipboardPasteTapped = ^(NSString *itemId) {
        [weakSelf.agent.clipboardSync pasteHistoryItemId:itemId];
    };
    cv.onDropToLiteChatTapped = ^(NSString * _Nullable textPayload) {
        [weakSelf dropPayloadToLiteChat:textPayload];
    };
}

- (void)setupCompanionOverlay {
    _companionOverlayView = [UIView new];
    _companionOverlayView.hidden = YES;
    _companionOverlayView.backgroundColor = [BTTheme canvasColor];
    _companionOverlayView.translatesAutoresizingMaskIntoConstraints = NO;
    [self.view addSubview:_companionOverlayView];
    [NSLayoutConstraint activateConstraints:@[
        [_companionOverlayView.leadingAnchor constraintEqualToAnchor:self.view.leadingAnchor],
        [_companionOverlayView.trailingAnchor constraintEqualToAnchor:self.view.trailingAnchor],
        [_companionOverlayView.topAnchor constraintEqualToAnchor:self.view.topAnchor],
        [_companionOverlayView.bottomAnchor constraintEqualToAnchor:self.view.bottomAnchor]
    ]];

    _overlayCompanionView = [BTCompanionSurfaceView new];
    _overlayCompanionView.fullScreenOverlayMode = YES;
    _overlayCompanionView.translatesAutoresizingMaskIntoConstraints = NO;
    [self configureCompanionSurfaceView:_overlayCompanionView];
    [_companionOverlayView addSubview:_overlayCompanionView];
    [NSLayoutConstraint activateConstraints:@[
        [_overlayCompanionView.leadingAnchor constraintEqualToAnchor:_companionOverlayView.leadingAnchor],
        [_overlayCompanionView.trailingAnchor constraintEqualToAnchor:_overlayCompanionView.trailingAnchor],
        [_overlayCompanionView.topAnchor constraintEqualToAnchor:_companionOverlayView.topAnchor],
        [_overlayCompanionView.bottomAnchor constraintEqualToAnchor:_companionOverlayView.bottomAnchor]
    ]];

    __weak typeof(self) weakSelf = self;
    _floatingMediaDock = [BTFloatingMediaDock new];
    [_floatingMediaDock installInSuperview:_companionOverlayView];
    _floatingMediaDock.onPlayPauseTapped = ^{ [weakSelf handlePlayPause]; };
    _floatingMediaDock.onPreviousTapped = ^{ [weakSelf sendWindowsMediaCommand:@"previous" seconds:0]; };
    _floatingMediaDock.onNextTapped = ^{ [weakSelf sendWindowsMediaCommand:@"next" seconds:0]; };
    _floatingMediaDock.onVolumeChanged = ^(float value) {
        BTViewController *strong = weakSelf;
        if (!strong) return;
        [strong.agent setPhoneVolume:value];
        if (strong->_directPlayer.independentActive) {
            [strong->_directPlayer applyAudioFocusMute:(value <= 0.001f) volume:value];
        }
        [strong->_mediaVC.nowPlayingView updateVolume:value];
    };
    _floatingMediaDock.onOpenMediaVideoTapped = ^{
        BTViewController *strong = weakSelf;
        if (!strong) return;
        [strong setCompanionOverlayVisible:NO recordDismissal:YES];
        strong.selectedIndex = BTTabMedia;
        if (strong->_directPlayer.hasVideoTrack || [strong->_latestPlayerSnapshot[@"readyForDisplay"] boolValue]) {
            [strong presentNativeVideoPlayer];
        }
    };
    _floatingMediaDock.onDismissOverlayTapped = ^{
        [weakSelf setCompanionOverlayVisible:NO recordDismissal:YES];
    };
    _floatingMediaDock.onPinToggleTapped = ^{
        BTViewController *strong = weakSelf;
        if (!strong) return;
        [strong.agent sendControlMessage:@"companion.surface.event" body:@{
            @"deviceId": @"iphone",
            @"profileId": @"current",
            @"widgetId": @"floating_pin",
            @"action": @"pin_toggle"
        } channel:1];
    };
    [self refreshFloatingMediaDock];
}

- (BOOL)shouldAutoPopoverProfile:(NSString *)profileId {
    NSString *pid = [profileId lowercaseString];
    return [pid isEqualToString:@"meeting"] ||
           [pid isEqualToString:@"minecraft"] ||
           [pid isEqualToString:@"window_portal"] ||
           [pid isEqualToString:@"game"] ||
           [pid isEqualToString:@"vscode"] ||
           [pid isEqualToString:@"browser"] ||
           [pid isEqualToString:@"creative"] ||
           [pid isEqualToString:@"chat"];
}

- (void)setCompanionOverlayVisible:(BOOL)visible recordDismissal:(BOOL)recordDismissal {
    if (visible && _fullscreenVideo) return;
    if (!visible && recordDismissal && _lastCompanionSignature.length) {
        _dismissedOverlaySignature = [_lastCompanionSignature copy];
    }
    if (_companionOverlayView) {
        _companionOverlayView.hidden = !visible;
        if (visible) {
            [self.view bringSubviewToFront:_companionOverlayView];
        }
    }
    if (_notificationOverlay) {
        [self.view bringSubviewToFront:_notificationOverlay];
    }
    [self updateTabBarVisibilityForSize:self.view.bounds.size];
    [self setNeedsStatusBarAppearanceUpdate];
}

- (void)refreshFloatingMediaDock {
    if (!_floatingMediaDock) return;
    NSDictionary *session = [_latestHostMediaState[@"session"] isKindOfClass:NSDictionary.class] ? _latestHostMediaState[@"session"] : @{};
    BOOL indie = [_latestPlayerSnapshot[@"independentActive"] boolValue] || (_embedController != nil);
    NSString *title = indie ? BTSafeStr(_latestPlayerSnapshot[@"title"], @"External PiP") : BTSafeStr(session[@"title"], @"");
    NSString *artist = indie ? BTSafeStr(_latestPlayerSnapshot[@"artist"], @"Đang phát trên iPhone") : BTSafeStr(session[@"artist"], @"");
    if (!title.length) title = _usbConnected ? @"PC đang kết nối" : @"BackThread Media";
    if (!artist.length) artist = _usbConnected ? @"Sẵn sàng điều khiển" : @"Chờ kết nối";
    BOOL playing = indie
        ? [_latestPlayerSnapshot[@"isPlaying"] boolValue]
        : [BTSafeStr(session[@"state"], @"") isEqualToString:@"Playing"];
    float vol = _agent ? [_agent currentVolume] : 1.0f;
    [_floatingMediaDock updateTitle:title artist:artist playing:playing volume:vol];
}

- (void)setupNotificationOverlay {
    __weak typeof(self) weakSelf = self;
    _notificationOverlay = [BTNotificationOverlayView new];
    _notificationOverlay.translatesAutoresizingMaskIntoConstraints = NO;
    _notificationOverlay.onDismissed = ^(NSInteger priority) {
        (void)priority;
        BTViewController *strong = weakSelf;
        if (!strong) return;
        [strong setNeedsStatusBarAppearanceUpdate];
        if (@available(iOS 11.0, *)) {
            [strong setNeedsUpdateOfHomeIndicatorAutoHidden];
        }
    };
    [self.view addSubview:_notificationOverlay];
    [NSLayoutConstraint activateConstraints:@[
        [_notificationOverlay.leadingAnchor constraintEqualToAnchor:self.view.leadingAnchor],
        [_notificationOverlay.trailingAnchor constraintEqualToAnchor:self.view.trailingAnchor],
        [_notificationOverlay.topAnchor constraintEqualToAnchor:self.view.topAnchor],
        [_notificationOverlay.bottomAnchor constraintEqualToAnchor:self.view.bottomAnchor]
    ]];
}

#pragma mark - Status Bar & Tab Lifecycle

- (void)updateTabBarVisibilityForSize:(CGSize)size {
    BOOL landscape = size.width > size.height;
    BOOL overlayShown = (_companionOverlayView != nil && !_companionOverlayView.hidden);
    BOOL hideBar = overlayShown || ((self.selectedIndex == BTTabMedia) && (_fullscreenVideo || landscape));
    if (self.tabBar.hidden != hideBar) {
        self.tabBar.hidden = hideBar;
    }
}

- (void)viewDidLayoutSubviews {
    [super viewDidLayoutSubviews];
    [self updateTabBarVisibilityForSize:self.view.bounds.size];
}

- (void)viewWillTransitionToSize:(CGSize)size withTransitionCoordinator:(id<UIViewControllerTransitionCoordinator>)coordinator {
    [super viewWillTransitionToSize:size withTransitionCoordinator:coordinator];
    [coordinator animateAlongsideTransition:^(id<UIViewControllerTransitionCoordinatorContext> ctx) {
        (void)ctx;
        [self updateTabBarVisibilityForSize:size];
        [self setNeedsStatusBarAppearanceUpdate];
        if (@available(iOS 11.0, *)) {
            [self setNeedsUpdateOfHomeIndicatorAutoHidden];
        }
        [self->_mediaVC.nowPlayingView setNeedsLayout];
    } completion:^(id<UIViewControllerTransitionCoordinatorContext> ctx) {
        (void)ctx;
        [self updateTabBarVisibilityForSize:self.view.bounds.size];
        [self setNeedsStatusBarAppearanceUpdate];
        if (@available(iOS 11.0, *)) {
            [self setNeedsUpdateOfHomeIndicatorAutoHidden];
        }
        [self->_mediaVC.nowPlayingView setNeedsLayout];
        [self->_agent notifyScreenMetricsChanged];
    }];
}

- (UIStatusBarStyle)preferredStatusBarStyle {
    return (self.selectedIndex == BTTabMedia) ? UIStatusBarStyleLightContent : UIStatusBarStyleDefault;
}

- (BOOL)prefersStatusBarHidden {
    if (_notificationOverlay.fullscreenActive) return NO;
    if (_fullscreenVideo && self.selectedIndex == BTTabMedia) return YES;
    return (self.selectedIndex == BTTabMedia) && (self.view.bounds.size.width > self.view.bounds.size.height);
}

- (BOOL)prefersHomeIndicatorAutoHidden {
    if (_notificationOverlay.fullscreenActive) return NO;
    BOOL landscapeMedia = (self.selectedIndex == BTTabMedia) && (self.view.bounds.size.width > self.view.bounds.size.height);
    return landscapeMedia || (_fullscreenVideo && self.selectedIndex == BTTabMedia);
}

- (UIRectEdge)preferredScreenEdgesDeferringSystemGestures {
    if (_notificationOverlay.fullscreenActive) return UIRectEdgeNone;
    return (_fullscreenVideo && self.selectedIndex == BTTabMedia) ? UIRectEdgeBottom : UIRectEdgeNone;
}

- (void)tabBarController:(UITabBarController *)tabBarController didSelectViewController:(UIViewController *)viewController {
    (void)tabBarController; (void)viewController;
    NSString *tabName = @"now";
    switch ((BTTabIndex)self.selectedIndex) {
        case BTTabMedia:
            tabName = _ambientDimmed ? @"ambient" : (_fullscreenVideo ? @"video" : @"now");
            break;
        case BTTabCompanion:
            tabName = @"companion";
            break;
        case BTTabActions:
            tabName = @"actions";
            break;
        case BTTabActivity:
            tabName = @"history";
            break;
        case BTTabSettings:
            tabName = @"settings";
            break;
    }
    [self updateTabBarVisibilityForSize:self.view.bounds.size];
    [self setNeedsStatusBarAppearanceUpdate];
    if (@available(iOS 11.0, *)) {
        [self setNeedsUpdateOfHomeIndicatorAutoHidden];
    }
    [self.agent sendViewportTab:tabName awake:YES dimmed:(_ambientDimmed && self.selectedIndex == BTTabMedia)];
}

- (void)setVideoFullscreen:(BOOL)fullscreen ambient:(BOOL)ambient {
    _fullscreenVideo = fullscreen;
    _ambientDimmed = fullscreen && ambient;
    if (fullscreen) {
        [self setCompanionOverlayVisible:NO recordDismissal:NO];
    }
    self.selectedIndex = BTTabMedia;
    [self updateTabBarVisibilityForSize:self.view.bounds.size];
    [self updateVideoPresentation];
    [self setNeedsStatusBarAppearanceUpdate];
    if (@available(iOS 11.0, *)) {
        [self setNeedsUpdateOfHomeIndicatorAutoHidden];
        [self setNeedsUpdateOfScreenEdgesDeferringSystemGestures];
    }
    NSString *tabName = _ambientDimmed ? @"ambient" : (fullscreen ? @"video" : @"now");
    [self.agent sendViewportTab:tabName awake:YES dimmed:_ambientDimmed];
}

- (void)updateVideoPresentation {
    [_mediaVC updateVideoFullscreen:NO ambient:NO showCompact:NO];
    if (_companionOverlayView && !_companionOverlayView.hidden) {
        [self.view bringSubviewToFront:_companionOverlayView];
    }
    [self.view bringSubviewToFront:_notificationOverlay];
}

- (void)presentNativeVideoPlayer {
    if (_nativeVideoVC || !_directPlayer.player) return;
    BTNativeVideoViewController *vc = [BTNativeVideoViewController new];
    vc.player = _directPlayer.player;
    vc.showsPlaybackControls = YES;
    vc.entersFullScreenWhenPlaybackBegins = NO;
    vc.modalPresentationStyle = UIModalPresentationFullScreen;
    __weak typeof(self) weakSelf = self;
    vc.onDismissed = ^{
        BTViewController *strong = weakSelf;
        if (!strong) return;
        BOOL wasProgrammatic = strong->_dismissingVideoProgrammatically;
        strong->_nativeVideoVC = nil;
        strong->_autoEnteredSessionId = nil;
        strong->_fullscreenVideo = NO;
        strong->_dismissingVideoProgrammatically = NO;
        if (!wasProgrammatic && (strong->_directPlayer.independentActive || strong->_directPlayer.player.currentItem != nil)) {
            [strong handleReturnToWindows];
        } else {
            [strong updateTabBarVisibilityForSize:strong.view.bounds.size];
            [strong updateVideoPresentation];
            [strong refreshMediaUI];
        }
    };
    _nativeVideoVC = vc;
    self.selectedIndex = BTTabMedia;
    [self presentViewController:vc animated:YES completion:nil];
}

- (void)dismissNativeVideoPlayerProgrammatically {
    if (!_nativeVideoVC) return;
    _dismissingVideoProgrammatically = YES;
    BTNativeVideoViewController *vc = _nativeVideoVC;
    __weak typeof(self) weakSelf = self;
    [vc dismissViewControllerAnimated:YES completion:^{
        BTViewController *strong = weakSelf;
        if (!strong) return;
        strong->_dismissingVideoProgrammatically = NO;
        if (strong->_nativeVideoVC == vc) {
            strong->_nativeVideoVC = nil;
        }
    }];
}

#pragma mark - Media & Agent Actions

- (void)handlePlayPause {
    if (_directPlayer.independentActive) {
        [_directPlayer togglePlayPause];
    } else {
        [self sendWindowsMediaCommand:@"toggle" seconds:0];
    }
}

- (void)handleSeek:(double)seconds {
    if (_directPlayer.independentActive) {
        [_directPlayer seekToSeconds:seconds];
    } else {
        [self sendWindowsMediaCommand:@"seek" seconds:seconds];
    }
}

- (void)sendWindowsMediaCommand:(NSString *)command seconds:(double)seconds {
    NSDictionary *session = [_latestHostMediaState[@"session"] isKindOfClass:NSDictionary.class] ? _latestHostMediaState[@"session"] : @{};
    NSMutableDictionary *body = [@{@"command": command} mutableCopy];
    if ([command isEqualToString:@"seek"]) body[@"seconds"] = @(seconds);
    if ([session[@"source"] isKindOfClass:NSString.class]) body[@"source"] = session[@"source"];
    [self.agent command:@"media.command" body:body];
}

- (void)handleReturnToWindows {
    _autoEnteredSessionId = nil;
    [self dismissNativeVideoPlayerProgrammatically];
    double pos = 0;
    if (_embedController) {
        [self teardownYouTubeEmbed];
    } else {
        pos = [_directPlayer stopAndReturnToWindows];
    }
    [self.agent sendMediaMessage:@"media.return_to_windows" body:@{
        @"resumeWindows": @YES,
        @"positionSeconds": @(pos)
    }];
    if (_fullscreenVideo) {
        [self setVideoFullscreen:NO ambient:NO];
    }
}

- (void)applyLocalFocusPolicy:(NSString *)policy {
    _focusPolicy = [policy copy] ?: @"Auto";
    BOOL mute = [_focusPolicy isEqualToString:@"KeepVideoMuteAudio"] || [_focusPolicy isEqualToString:@"LivePcmOnly"];
    BOOL duck = [_focusPolicy isEqualToString:@"DuckVideo"] || [_focusPolicy isEqualToString:@"LivePcmPrioritized"];
    float vol = mute ? 0.0f : (duck ? 0.35f : 1.0f);
    [[BTAudioSessionCoordinator sharedCoordinator] updateFocusPolicy:_focusPolicy muteIndependent:mute independentVolume:vol duck:duck];
    [_directPlayer applyAudioFocusMute:mute volume:vol];
    [self.agent sendMediaMessage:@"media.focus.set" body:@{@"policy": _focusPolicy}];
    [self refreshMediaUI];
}

- (void)applyQualityCap:(NSString *)cap {
    _qualityCap = [cap copy] ?: @"auto";
    [_directPlayer applyQualityCap:_qualityCap];
    [self refreshMediaUI];
}

- (void)applyKeepAwake:(BOOL)awake {
    _keepAwake = awake;
    _directPlayer.keepScreenAwake = awake;
    [self refreshMediaUI];
}

- (void)invokeQuickAction:(NSString *)actionId {
    if (!actionId.length) return;
    [self.agent command:@"action.invoke" body:@{@"actionId": actionId}];
}

- (void)handleDirectPlayerSnapshot:(NSDictionary *)snapshot {
    _latestPlayerSnapshot = snapshot ?: @{@"independentActive": @NO};

    NSString *sid = BTSafeStr(_latestPlayerSnapshot[@"sessionId"], @"");
    BOOL active = [_latestPlayerSnapshot[@"independentActive"] boolValue];
    BOOL hasVideo = [_latestPlayerSnapshot[@"readyForDisplay"] boolValue] || [_latestPlayerSnapshot[@"videoWidth"] intValue] > 0;
    NSString *stage = BTSafeStr(_latestPlayerSnapshot[@"stage"], @"");
    if (active || [stage isEqualToString:@"failed"] || [stage isEqualToString:@"cancelled"]) {
        [_mediaVC.nowPlayingView setOffloadPending:NO message:nil];
    }
    if ((active || [stage isEqualToString:@"ready"] || [stage isEqualToString:@"playing"]) &&
        (_directPlayer.hasVideoTrack || hasVideo) &&
        sid.length && ![sid isEqualToString:_autoEnteredSessionId]) {
        _autoEnteredSessionId = [sid copy];
        [self presentNativeVideoPlayer];
    } else {
        [self updateVideoPresentation];
    }

    [self refreshMediaUI];
}

- (void)presentYouTubeEmbedFromPayload:(NSDictionary *)body {
    [self teardownYouTubeEmbed];
    NSURL *url = [NSURL URLWithString:BTSafeStr(body[@"url"], @"")];
    if (!url) return;

    _embedSessionId = [BTSafeStr(body[@"sessionId"], @"") copy];
    _embedGeneration = [body[@"generation"] unsignedLongLongValue];
    NSString *title = BTSafeStr(body[@"title"], @"YouTube Embed");

    [[BTAudioSessionCoordinator sharedCoordinator] activateForIndependentMedia:nil];

    BTYouTubeEmbedController *embed = [[BTYouTubeEmbedController alloc] initWithEmbedURL:url
                                                                                   title:title
                                                                               sessionId:_embedSessionId
                                                                              generation:_embedGeneration];
    __weak typeof(self) weakSelf = self;
    embed.onConfirmed = ^(NSString *sid, uint64_t gen) {
        [weakSelf.agent sendMediaMessage:@"media.handoff.status" body:@{
            @"sessionId": sid,
            @"generation": @(gen),
            @"stage": @"confirmed",
            @"isPlaying": @YES,
            @"readyForDisplay": @YES
        }];
    };
    embed.onFallbackRequested = ^(NSString *sid, uint64_t gen, NSString *reason) {
        BTViewController *strong = weakSelf;
        if (!strong) return;
        [strong teardownYouTubeEmbed];
        [strong.agent sendMediaMessage:@"media.handoff.status" body:@{
            @"sessionId": sid,
            @"generation": @(gen),
            @"stage": @"returned",
            @"reason": reason ?: @"Embed closed",
            @"fallbackSuggested": @YES
        }];
        [strong.agent sendMediaMessage:@"media.return_to_windows" body:@{@"resumeWindows": @YES}];
        [strong refreshMediaUI];
    };

    _embedController = embed;
    [_mediaVC addChildViewController:embed];
    embed.view.translatesAutoresizingMaskIntoConstraints = NO;
    [_mediaVC.embedHostView addSubview:embed.view];
    [NSLayoutConstraint activateConstraints:@[
        [embed.view.leadingAnchor constraintEqualToAnchor:_mediaVC.embedHostView.leadingAnchor],
        [embed.view.trailingAnchor constraintEqualToAnchor:_mediaVC.embedHostView.trailingAnchor],
        [embed.view.topAnchor constraintEqualToAnchor:_mediaVC.embedHostView.topAnchor],
        [embed.view.bottomAnchor constraintEqualToAnchor:_mediaVC.embedHostView.bottomAnchor]
    ]];
    [embed didMoveToParentViewController:_mediaVC];
    _mediaVC.embedHostView.hidden = NO;
    self.selectedIndex = BTTabMedia;
    [self updateTabBarVisibilityForSize:self.view.bounds.size];
    [self updateVideoPresentation];
    [self refreshMediaUI];
}

- (void)teardownYouTubeEmbed {
    if (!_embedController) return;
    [_embedController willMoveToParentViewController:nil];
    [_embedController.view removeFromSuperview];
    [_embedController removeFromParentViewController];
    _embedController = nil;
    _mediaVC.embedHostView.hidden = YES;
    _embedSessionId = nil;
    _embedGeneration = 0;
    [[BTAudioSessionCoordinator sharedCoordinator] deactivateIndependentMedia];
}

#pragma mark - Agent Message Dispatch

- (void)receive:(NSString *)type body:(NSDictionary *)body {
    if (!self.isViewLoaded) [self loadViewIfNeeded];
    if (!_directPlayer && _agent) [self bindAgent:_agent];

    if ([type isEqualToString:@"connection"]) {
        NSString *state = BTSafeStr(body[@"state"], @"");
        NSString *route = BTSafeStr(body[@"route"], @"");
        BOOL connected = [state hasPrefix:@"Connected"];
        _usbConnected = connected;
        [_directPlayer setUsbConnected:connected];

        if (connected) {
            BOOL isWifi = [route isEqualToString:@"Wi-Fi"] || [state containsString:@"Wi-Fi"];
            _mediaVC.statusDot.backgroundColor = BTSubtleConnectedDotColor();
            _connectionText = isWifi ? @"Wi-Fi" : @"USB";
            [self reportPhoneHealth];
        } else if (_directPlayer.independentActive || _embedController != nil) {
            _mediaVC.statusDot.backgroundColor = BTSubtleConnectedDotColor();
            _connectionText = @"Độc lập · Wi-Fi";
        } else {
            _mediaVC.statusDot.backgroundColor = [[BTTheme accentAmber] colorWithAlphaComponent:0.85];
            _connectionText = @"Chờ kết nối";
        }
        _mediaVC.connectionLabel.text = _connectionText;
        [_settingsVC updateConnectionText:_connectionText connected:connected];
        [self refreshMediaUI];
    } else if ([type isEqualToString:@"transport.wifi.provision"]) {
        NSString *pcName = BTSafeStr(body[@"pcName"], @"Windows PC");
        NSString *code = BTSafeStr(body[@"checkCode"], @"");
        [_actionsVC.quickActionsView showFeedbackText:[NSString stringWithFormat:@"Wi-Fi failover ready for %@ (%@)", pcName, code]];
    } else if ([type isEqualToString:@"rule.action"]) {
        NSString *action = BTSafeStr(body[@"action"], @"");
        NSString *target = BTSafeStr(body[@"target"], @"");
        if ([action isEqualToString:@"goto"]) {
            if ([target isEqualToString:@"hub"] || [target isEqualToString:@"media"] || [target isEqualToString:@"now"]) {
                [self setVideoFullscreen:NO ambient:NO];
            } else if ([target isEqualToString:@"pip"] || [target isEqualToString:@"video"]) {
                [self setVideoFullscreen:YES ambient:NO];
            } else if ([target isEqualToString:@"ambient"]) {
                [self setVideoFullscreen:YES ambient:YES];
            } else if ([target isEqualToString:@"actions"]) {
                self.selectedIndex = BTTabActions;
            } else if ([target isEqualToString:@"worker"] || [target isEqualToString:@"jobs"] || [target isEqualToString:@"history"]) {
                self.selectedIndex = BTTabActivity;
            } else if ([target isEqualToString:@"settings"]) {
                self.selectedIndex = BTTabSettings;
            }
        } else if ([action isEqualToString:@"ambient"]) {
            [self setVideoFullscreen:YES ambient:YES];
        }
    } else if ([type isEqualToString:@"offload.pip.suggest"]) {
        (void)body;
    } else if ([type isEqualToString:@"media.state"]) {
        _latestHostMediaState = body ?: @{};
        [self refreshMediaUI];
    } else if ([type isEqualToString:@"media.buffered.start"]) {
        [_directPlayer prepareBufferedStream:body ?: @{}];
    } else if ([type isEqualToString:@"media.buffered.eof"]) {
        [_directPlayer.bufferedEngine markEndOfStreamForStreamId:BTSafeStr(body[@"streamId"], @"")];
    } else if ([type isEqualToString:@"media.handoff"]) {
        if ([body[@"experimentalEmbed"] boolValue]) {
            [self presentYouTubeEmbedFromPayload:body];
        } else {
            [self teardownYouTubeEmbed];
            [_directPlayer startHandoffWithPayload:body ?: @{}];
        }
    } else if ([type isEqualToString:@"media.handoff.cancel"]) {
        _autoEnteredSessionId = nil;
        [self dismissNativeVideoPlayerProgrammatically];
        [self teardownYouTubeEmbed];
        [_directPlayer cancelHandoffWithReason:BTSafeStr(body[@"reason"], @"Cancelled by Windows")];
        if (_fullscreenVideo) [self setVideoFullscreen:NO ambient:NO];
    } else if ([type isEqualToString:@"media.return_to_windows"]) {
        _autoEnteredSessionId = nil;
        [self dismissNativeVideoPlayerProgrammatically];
        [self teardownYouTubeEmbed];
        [_directPlayer stopAndReturnToWindows];
        if (_fullscreenVideo) [self setVideoFullscreen:NO ambient:NO];
    } else if ([type isEqualToString:@"media.focus.set"]) {
        NSString *policy = BTSafeStr(body[@"policy"], @"Auto");
        _focusPolicy = [policy copy];
        BOOL mute = [body[@"muteVideoAudio"] boolValue];
        BOOL duck = [body[@"duckVideo"] boolValue];
        float vol = body[@"volume"] ? [body[@"volume"] floatValue] : (duck ? 0.35f : 1.0f);
        [[BTAudioSessionCoordinator sharedCoordinator] updateFocusPolicy:policy muteIndependent:mute independentVolume:vol duck:duck];
        [_directPlayer applyAudioFocusMute:mute volume:vol];
        [self refreshMediaUI];
    } else if ([type isEqualToString:@"media.mode.select"]) {
        NSMutableDictionary *merged = [_latestHostMediaState mutableCopy] ?: [NSMutableDictionary new];
        if (body[@"mode"]) merged[@"mode"] = body[@"mode"];
        if (body[@"provider"]) merged[@"provider"] = body[@"provider"];
        _latestHostMediaState = merged;
        [self refreshMediaUI];
    } else if ([type isEqualToString:@"media.command"]) {
        [_directPlayer applyRemoteCommand:body ?: @{}];
    } else if ([type isEqualToString:@"deck.snapshot"]) {
        [_actionsVC.quickActionsView updateDeckSnapshot:body ?: @{}];
    } else if ([type isEqualToString:@"action.registry"]) {
        NSArray *raw = [body[@"actions"] isKindOfClass:NSArray.class] ? body[@"actions"] : @[];
        NSMutableArray *filtered = [NSMutableArray new];
        for (id item in raw) {
            if (filtered.count >= 32) break;
            if ([item isKindOfClass:NSDictionary.class] && [item[@"id"] isKindOfClass:NSString.class] && [item[@"title"] isKindOfClass:NSString.class]) {
                [filtered addObject:item];
            }
        }
        _actions = filtered;
        [_actionsVC.quickActionsView updateActions:_actions];
        [self refreshAuxiliaryDiagnostics];
    } else if ([type isEqualToString:@"job.progress"]) {
        _latestJob = body ?: @{};
        [self refreshAuxiliaryDiagnostics];
    } else if ([type isEqualToString:@"event.publish"]) {
        [self presentNotificationEvent:body ?: @{}];
    } else if ([type isEqualToString:@"audio.volume"]) {
        NSNumber *valNum = [body[@"value"] isKindOfClass:NSNumber.class] ? body[@"value"] : nil;
        if (valNum) {
            [_mediaVC.nowPlayingView updateVolume:valNum.floatValue];
        }
    } else if ([type isEqualToString:@"filedrag.incoming"]) {
        NSString *label = BTSafeStr(body[@"label"], @"File");
        NSString *mode = BTSafeStr(body[@"mode"], @"promise");
        NSMutableDictionary *snap = [[_agent meshKvmStatusSnapshot] mutableCopy];
        snap[@"statusMessage"] = [NSString stringWithFormat:@"Incoming drag: %@", label];
        [_settingsVC updateMeshStatus:snap];
#if !BT_BUILD_ROOTED
        /* In Stock iOS without SpringBoard HUD, offer immediate banner accept for promise drops */
        if (![mode isEqualToString:@"speculative"]) {
            [_agent.fileDropManager acceptActiveOfferExplicitly];
        }
#else
        (void)mode;
#endif
    } else if ([type isEqualToString:@"filedrag.completed"]) {
        NSString *summary = BTSafeStr(body[@"summary"], @"File");
        NSString *path = BTSafeStr(body[@"path"], @"");
        NSString *action = BTSafeStr(body[@"action"], @"saved");
        NSMutableDictionary *snap = [[_agent meshKvmStatusSnapshot] mutableCopy];
        snap[@"statusMessage"] = [NSString stringWithFormat:@"Received: %@", summary];
        [_settingsVC updateMeshStatus:snap];
        [_actionsVC.quickActionsView showFeedbackText:[NSString stringWithFormat:@"Dropped -> %@", summary]];
        if ([action isEqualToString:@"install-package"] && path.length > 0 && self.presentedViewController == nil) {
            UIAlertController *pkgAlert = [UIAlertController alertControllerWithTitle:@"Package Ready"
                                                                              message:[NSString stringWithFormat:@"Saved %@. Open in Filza / Sileo / Files?", summary]
                                                                       preferredStyle:UIAlertControllerStyleAlert];
            [pkgAlert addAction:[UIAlertAction actionWithTitle:@"Open With..." style:UIAlertActionStyleDefault handler:^(UIAlertAction * _Nonnull a) {
                (void)a;
                [self shareFileAtPath:path];
            }]];
            [pkgAlert addAction:[UIAlertAction actionWithTitle:@"Later" style:UIAlertActionStyleCancel handler:nil]];
            [self presentViewController:pkgAlert animated:YES completion:nil];
        }
    } else if ([type isEqualToString:@"companion.surface.update"]) {
        NSDictionary *doc = body ?: @{};
        [_companionVC.companionView updateSurfaceDocument:doc];
        [_overlayCompanionView updateSurfaceDocument:doc];
        BOOL isPinned = [doc[@"pinned"] respondsToSelector:@selector(boolValue)] && [doc[@"pinned"] boolValue];
        [_floatingMediaDock setPinned:isPinned];
        NSString *pid = BTSafeStr(doc[@"profileId"], @"default");
        NSString *revStr = [doc[@"revision"] respondsToSelector:@selector(stringValue)] ? [doc[@"revision"] stringValue] : @"0";
        NSString *sig = [NSString stringWithFormat:@"%@:%@", pid, revStr];
        _lastCompanionSignature = sig;
        if ([self shouldAutoPopoverProfile:pid]) {
            if (![sig isEqualToString:_dismissedOverlaySignature] && !_fullscreenVideo) {
                [self setCompanionOverlayVisible:YES recordDismissal:NO];
            }
        } else {
            _dismissedOverlaySignature = nil;
            [self setCompanionOverlayVisible:NO recordDismissal:NO];
        }
    } else if ([type isEqualToString:@"companion.camera.request"]) {
        [self presentContinuityCamera];
    } else if ([type isEqualToString:@"clipboard.history"]) {
        NSArray *hist = [body[@"history"] isKindOfClass:NSArray.class] ? body[@"history"] : @[];
        [_companionVC.companionView updateClipboardHistory:hist];
        [_overlayCompanionView updateClipboardHistory:hist];
    } else if ([type isEqualToString:@"filedrag.error"]) {
        NSString *err = BTSafeStr(body[@"error"], @"File drop failed");
        NSMutableDictionary *snap = [[_agent meshKvmStatusSnapshot] mutableCopy];
        snap[@"statusMessage"] = err;
        [_settingsVC updateMeshStatus:snap];
    } else if ([type isEqualToString:@"error"]) {
        NSString *err = BTSafeStr(body[@"error"], @"The host rejected the request");
        [_mediaVC.nowPlayingView setOffloadPending:NO message:err];
        _mediaVC.connectionLabel.text = err;
        [_settingsVC updateConnectionText:err connected:NO];
        [_actionsVC.quickActionsView showFeedbackText:err];
    }
}

#pragma mark - Native iOS Notifications & Persistent History

- (NSString *)notificationHistoryPath {
    NSString *dir = [NSHomeDirectory() stringByAppendingPathComponent:@"Library/BackThread"];
    [[NSFileManager defaultManager] createDirectoryAtPath:dir
                              withIntermediateDirectories:YES
                                               attributes:@{NSFilePosixPermissions: @0700}
                                                    error:nil];
    return [dir stringByAppendingPathComponent:@"notification-history.json"];
}

- (void)setupNativeNotifications {
    UNUserNotificationCenter *center = [UNUserNotificationCenter currentNotificationCenter];
    center.delegate = self;
    [center requestAuthorizationWithOptions:(UNAuthorizationOptionAlert | UNAuthorizationOptionSound | UNAuthorizationOptionBadge)
                          completionHandler:^(BOOL granted, NSError * _Nullable error) {
        (void)granted;
        (void)error;
    }];
}

- (void)loadNotificationHistory {
    NSData *raw = [NSData dataWithContentsOfFile:[self notificationHistoryPath]];
    if (raw.length > 0) {
        id parsed = [NSJSONSerialization JSONObjectWithData:raw options:0 error:nil];
        if ([parsed isKindOfClass:NSArray.class]) {
            [_events removeAllObjects];
            for (id item in (NSArray *)parsed) {
                if ([item isKindOfClass:NSDictionary.class]) {
                    [_events addObject:item];
                }
            }
            while (_events.count > 128) [_events removeObjectAtIndex:0];
        }
    }
    [self refreshAuxiliaryDiagnostics];
}

- (void)saveNotificationHistory {
    NSData *data = [NSJSONSerialization dataWithJSONObject:_events options:0 error:nil];
    if (!data) return;
    NSString *path = [self notificationHistoryPath];
    [data writeToFile:path options:NSDataWritingAtomic error:nil];
    [[NSFileManager defaultManager] setAttributes:@{
        NSFilePosixPermissions: @0600,
        NSFileProtectionKey: NSFileProtectionCompleteUntilFirstUserAuthentication
    } ofItemAtPath:path error:nil];
}

- (void)presentNotificationEvent:(NSDictionary *)event {
    NSString *eid = BTSafeStr(event[@"id"], @"");
    if (!eid.length) {
        eid = [[[NSUUID UUID] UUIDString] lowercaseString];
    }

    for (NSDictionary *existing in _events) {
        if ([BTSafeStr(existing[@"id"], @"") isEqualToString:eid]) {
            return;
        }
    }

    NSISO8601DateFormatter *isoFmt = [NSISO8601DateFormatter new];
    isoFmt.formatOptions = NSISO8601DateFormatWithInternetDateTime;
    NSMutableDictionary *record = [NSMutableDictionary dictionaryWithDictionary:event ?: @{}];
    record[@"id"] = eid;
    if (![record[@"receivedAt"] isKindOfClass:NSString.class]) {
        record[@"receivedAt"] = [isoFmt stringFromDate:[NSDate date]];
    }
    record[@"read"] = @NO;

    [_events addObject:[record copy]];
    while (_events.count > 128) [_events removeObjectAtIndex:0];
    [self saveNotificationHistory];
    [self refreshAuxiliaryDiagnostics];

    NSInteger priority = [record[@"priority"] integerValue];
    if (priority <= 0) return;

    NSString *appName = BTSafeStr(record[@"appName"], BTSafeStr(record[@"source"], @"Windows"));
    NSString *title = BTSafeStr(record[@"title"], @"Notification");
    NSString *body = BTSafeStr(record[@"body"], @"");

    UNMutableNotificationContent *content = [UNMutableNotificationContent new];
    BOOL hasCleanApp = appName.length > 0
        && ![appName.lowercaseString isEqualToString:@"backthread"]
        && ![appName.lowercaseString isEqualToString:@"windows"];
    content.title = hasCleanApp ? appName : title;
    if (hasCleanApp && title.length > 0 && ![title isEqualToString:appName]) {
        content.subtitle = title;
    }
    content.body = body;
    content.threadIdentifier = hasCleanApp ? appName : @"BackThread";
    content.userInfo = @{@"eventId": eid};
    content.sound = [UNNotificationSound defaultSound];

    UNNotificationRequest *req = [UNNotificationRequest requestWithIdentifier:eid content:content trigger:nil];
    [[UNUserNotificationCenter currentNotificationCenter] addNotificationRequest:req withCompletionHandler:nil];

    if ([UIApplication sharedApplication].applicationState == UIApplicationStateActive) {
        [[UNUserNotificationCenter currentNotificationCenter] getNotificationSettingsWithCompletionHandler:^(UNNotificationSettings *settings) {
            if (settings.authorizationStatus != UNAuthorizationStatusAuthorized || settings.soundSetting != UNNotificationSettingEnabled) {
                dispatch_async(dispatch_get_main_queue(), ^{
                    if (priority >= 2) {
                        AudioServicesPlayAlertSound(1007);
                    } else {
                        AudioServicesPlaySystemSound(1007);
                    }
                });
            }
        }];
    }
}

- (void)openNotificationDetail:(NSDictionary *)event {
    NSString *eid = BTSafeStr(event[@"id"], @"");
    if (eid.length) {
        for (NSUInteger i = 0; i < _events.count; i++) {
            if ([BTSafeStr(_events[i][@"id"], @"") isEqualToString:eid]) {
                NSMutableDictionary *updated = [_events[i] mutableCopy];
                updated[@"read"] = @YES;
                _events[i] = [updated copy];
                [self saveNotificationHistory];
                [self refreshAuxiliaryDiagnostics];
                break;
            }
        }
    }

    NSString *appName = BTSafeStr(event[@"appName"], BTSafeStr(event[@"source"], @"Windows"));
    NSString *title = BTSafeStr(event[@"title"], @"Notification");
    NSString *body = BTSafeStr(event[@"body"], @"");
    NSString *header = [NSString stringWithFormat:@"%@ — %@", appName, title];

    UIAlertController *sheet = [UIAlertController alertControllerWithTitle:header
                                                                   message:body
                                                            preferredStyle:UIAlertControllerStyleAlert];
    __weak typeof(self) weakSelf = self;
    if (eid.length) {
        [sheet addAction:[UIAlertAction actionWithTitle:@"Delete"
                                                  style:UIAlertActionStyleDestructive
                                                handler:^(UIAlertAction * _Nonnull action) {
            (void)action;
            [weakSelf deleteNotificationWithId:eid];
        }]];
    }
    [sheet addAction:[UIAlertAction actionWithTitle:@"Done" style:UIAlertActionStyleCancel handler:nil]];
    if (self.presentedViewController == nil) {
        [self presentViewController:sheet animated:YES completion:nil];
    }
}

- (void)deleteNotificationWithId:(NSString *)eventId {
    if (!eventId.length) return;
    NSIndexSet *matches = [_events indexesOfObjectsPassingTest:^BOOL(NSDictionary *ev, NSUInteger idx, BOOL *stop) {
        (void)idx; (void)stop;
        return [BTSafeStr(ev[@"id"], @"") isEqualToString:eventId];
    }];
    if (matches.count > 0) {
        [_events removeObjectsAtIndexes:matches];
        [self saveNotificationHistory];
        [self refreshAuxiliaryDiagnostics];
        [[UNUserNotificationCenter currentNotificationCenter] removeDeliveredNotificationsWithIdentifiers:@[eventId]];
    }
}

- (void)clearNotificationHistory {
    [_events removeAllObjects];
    [self saveNotificationHistory];
    [self refreshAuxiliaryDiagnostics];
    [[UNUserNotificationCenter currentNotificationCenter] removeAllDeliveredNotifications];
}

- (void)userNotificationCenter:(UNUserNotificationCenter *)center
       willPresentNotification:(UNNotification *)notification
         withCompletionHandler:(void (^)(UNNotificationPresentationOptions options))completionHandler {
    (void)center;
    (void)notification;
#if defined(__IPHONE_14_0) && __IPHONE_OS_VERSION_MAX_ALLOWED >= __IPHONE_14_0
    if (@available(iOS 14.0, *)) {
        completionHandler(UNNotificationPresentationOptionBanner | UNNotificationPresentationOptionList | UNNotificationPresentationOptionSound);
        return;
    }
#endif
#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Wdeprecated-declarations"
    completionHandler(UNNotificationPresentationOptionAlert | UNNotificationPresentationOptionSound);
#pragma clang diagnostic pop
}

- (void)userNotificationCenter:(UNUserNotificationCenter *)center
didReceiveNotificationResponse:(UNNotificationResponse *)response
         withCompletionHandler:(void (^)(void))completionHandler {
    (void)center;
    NSString *eid = BTSafeStr(response.notification.request.content.userInfo[@"eventId"], @"");
    dispatch_async(dispatch_get_main_queue(), ^{
        self.selectedIndex = BTTabActivity;
        if (eid.length) {
            for (NSDictionary *ev in self->_events) {
                if ([BTSafeStr(ev[@"id"], @"") isEqualToString:eid]) {
                    [self openNotificationDetail:ev];
                    break;
                }
            }
        }
        completionHandler();
    });
}

#pragma mark - Refresh & Telemetry

- (void)refreshMediaUI {
    [_mediaVC.nowPlayingView updateWithHostMediaState:_latestHostMediaState
                                        playerSnapshot:_latestPlayerSnapshot
                                           embedActive:(_embedController != nil)
                                           focusPolicy:_focusPolicy
                                             connected:_usbConnected];
    [self refreshFloatingMediaDock];
    [_settingsVC setFocusPolicy:_focusPolicy qualityCap:_qualityCap keepAwake:_keepAwake];
    [self refreshAuxiliaryDiagnostics];
}

- (void)refreshAuxiliaryDiagnostics {
    NSDictionary *pcmStats = [_agent.audio statistics] ?: @{};
    NSDictionary *sessionStatus = [[BTAudioSessionCoordinator sharedCoordinator] statusSnapshot];

    NSDictionary *bufInfo = @{
        @"streamId": _directPlayer.bufferedEngine.activeStreamId ?: @"",
        @"receivedBytes": @(_directPlayer.bufferedEngine.receivedBytes),
        @"totalBytes": @(_directPlayer.bufferedEngine.totalBytes),
        @"eofReached": @(_directPlayer.bufferedEngine.eofReached)
    };
    [_activityVC updateWithJob:_latestJob
                memoryPressure:_agent.memoryPressure
                bufferedStatus:bufInfo
                        events:_events];

    [_settingsVC updateDiagnosticsWithConnection:_connectionText
                                        pcmStats:pcmStats
                                   sessionStatus:sessionStatus];
    if (_agent) {
        [_settingsVC updateMeshStatus:[_agent meshKvmStatusSnapshot]];
    }
    [_mediaVC.nowPlayingView updateNotificationCount:_events.count];
}

#pragma mark - Mesh KVM 2-Way File Drop Pickers

- (void)presentSendFilePicker {
#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Wdeprecated-declarations"
    UIDocumentPickerViewController *picker = [[UIDocumentPickerViewController alloc] initWithDocumentTypes:@[@"public.item"]
                                                                                                    inMode:UIDocumentPickerModeImport];
#pragma clang diagnostic pop
    picker.delegate = self;
    picker.allowsMultipleSelection = YES;
    [self presentViewController:picker animated:YES completion:nil];
}

- (void)presentSendPhotoPicker {
    if (![UIImagePickerController isSourceTypeAvailable:UIImagePickerControllerSourceTypePhotoLibrary]) {
        [self updateDropStatusBanner:@"Photo library unavailable"];
        return;
    }
    UIImagePickerController *picker = [UIImagePickerController new];
    picker.sourceType = UIImagePickerControllerSourceTypePhotoLibrary;
    picker.mediaTypes = @[@"public.image", @"public.movie"];
    picker.delegate = self;
    [self presentViewController:picker animated:YES completion:nil];
}

- (void)shareLastReceivedDrop {
    NSString *path = _agent.fileDropManager.lastReceivedPath;
    if (path.length) [self shareFileAtPath:path];
}

- (void)shareFileAtPath:(NSString *)path {
    NSURL *url = [NSURL fileURLWithPath:path];
    if (!url) return;
    UIActivityViewController *avc = [[UIActivityViewController alloc] initWithActivityItems:@[url] applicationActivities:nil];
    if (avc.popoverPresentationController) {
        avc.popoverPresentationController.sourceView = self.view;
        avc.popoverPresentationController.sourceRect = CGRectMake(CGRectGetMidX(self.view.bounds), CGRectGetMidY(self.view.bounds), 1, 1);
    }
    [self presentViewController:avc animated:YES completion:nil];
}

- (void)updateDropStatusBanner:(NSString *)message {
    NSMutableDictionary *snap = [[_agent meshKvmStatusSnapshot] mutableCopy] ?: [NSMutableDictionary new];
    snap[@"statusMessage"] = message ?: @"";
    [_settingsVC updateMeshStatus:snap];
}

- (void)pushSelectedFileURLsToMaster:(NSArray<NSURL *> *)urls {
    if (!urls.count) return;
    [self updateDropStatusBanner:@"Sending to PC/Mac..."];
    __weak typeof(self) weakSelf = self;
    [_agent sendFilesToActivePeer:urls autoSave:YES completion:^(BOOL ok, NSString *message) {
        BTViewController *strong = weakSelf;
        if (!strong) return;
        [strong updateDropStatusBanner:message ?: (ok ? @"Sent!" : @"Send failed")];
        [strong->_actionsVC.quickActionsView showFeedbackText:message ?: (ok ? @"Sent" : @"Failed")];
    }];
}

- (void)documentPicker:(UIDocumentPickerViewController *)controller didPickDocumentsAtURLs:(NSArray<NSURL *> *)urls {
    (void)controller;
    [self pushSelectedFileURLsToMaster:urls];
}

- (void)presentContinuityCamera {
    if (![UIImagePickerController isSourceTypeAvailable:UIImagePickerControllerSourceTypeCamera]) {
        [self presentSendPhotoPicker];
        return;
    }
    _continuityCameraMode = YES;
    UIImagePickerController *picker = [UIImagePickerController new];
    picker.delegate = self;
    picker.sourceType = UIImagePickerControllerSourceTypeCamera;
    [self presentViewController:picker animated:YES completion:nil];
}

- (void)dropPayloadToLiteChat:(nullable NSString *)textPayload {
    if (textPayload.length > 0) {
        [UIPasteboard generalPasteboard].string = textPayload;
    }
    NSURL *liteUrl = [NSURL URLWithString:@"litechat://"];
    if (liteUrl && [[UIApplication sharedApplication] canOpenURL:liteUrl]) {
        [[UIApplication sharedApplication] openURL:liteUrl options:@{} completionHandler:nil];
        return;
    }
    NSArray *items = textPayload.length > 0 ? @[textPayload] : @[@"BackThread Shared Snippet"];
    UIActivityViewController *share = [[UIActivityViewController alloc] initWithActivityItems:items applicationActivities:nil];
    [self presentViewController:share animated:YES completion:nil];
}

- (void)imagePickerController:(UIImagePickerController *)picker didFinishPickingMediaWithInfo:(NSDictionary<UIImagePickerControllerInfoKey, id> *)info {
    BOOL isContinuityCam = _continuityCameraMode;
    _continuityCameraMode = NO;
    NSURL *mediaUrl = info[UIImagePickerControllerMediaURL];
    NSURL *imageUrl = info[UIImagePickerControllerImageURL];
    NSURL *chosenUrl = mediaUrl ?: imageUrl;
    UIImage *rawImg = info[UIImagePickerControllerOriginalImage];
    if (!chosenUrl && rawImg) {
        NSData *jpg = UIImageJPEGRepresentation(rawImg, isContinuityCam ? 0.80 : 0.94);
        if (jpg) {
            NSString *fname = [NSString stringWithFormat:@"BackThreadCam_%@.jpg", [[[NSUUID UUID] UUIDString] substringToIndex:6]];
            NSString *tmpPath = [NSTemporaryDirectory() stringByAppendingPathComponent:fname];
            if ([jpg writeToFile:tmpPath atomically:YES]) {
                chosenUrl = [NSURL fileURLWithPath:tmpPath];
            }
        }
    }
    [picker dismissViewControllerAnimated:YES completion:^{
        if (isContinuityCam && rawImg) {
            CGSize orig = rawImg.size;
            CGFloat maxSide = MAX(orig.width, orig.height);
            CGFloat scale = (maxSide > 1280.0) ? (1280.0 / maxSide) : 1.0;
            CGSize targetSz = CGSizeMake(floor(orig.width * scale), floor(orig.height * scale));
            UIGraphicsImageRenderer *ren = [[UIGraphicsImageRenderer alloc] initWithSize:targetSz];
            UIImage *scaled = [ren imageWithActions:^(UIGraphicsImageRendererContext *ctx) {
                (void)ctx;
                [rawImg drawInRect:CGRectMake(0, 0, targetSz.width, targetSz.height)];
            }];
            NSData *smallJpg = UIImageJPEGRepresentation(scaled, 0.72);
            if (smallJpg && smallJpg.length <= 42000) {
                NSString *b64 = [smallJpg base64EncodedStringWithOptions:0];
                [self.agent sendControlMessage:@"companion.camera.result" body:@{
                    @"filename": [NSString stringWithFormat:@"BackThreadCam_%@.jpg", [[[NSUUID UUID] UUIDString] substringToIndex:6]],
                    @"imageBase64": b64 ?: @""
                } channel:1];
                return;
            }
            if (chosenUrl) {
                [self pushSelectedFileURLsToMaster:@[chosenUrl]];
            }
            return;
        }
        if (chosenUrl) {
            [self pushSelectedFileURLsToMaster:@[chosenUrl]];
        } else {
            [self updateDropStatusBanner:@"Could not read selected photo/video"];
        }
    }];
}

- (void)imagePickerControllerDidCancel:(UIImagePickerController *)picker {
    _continuityCameraMode = NO;
    [picker dismissViewControllerAnimated:YES completion:nil];
}

- (void)reportPhoneHealth {
    float level = [UIDevice currentDevice].batteryLevel;
    if (level < 0) return;
    int pct = (int)llroundf(level * 100.0f);
    UIDeviceBatteryState st = [UIDevice currentDevice].batteryState;
    BOOL charging = (st == UIDeviceBatteryStateCharging || st == UIDeviceBatteryStateFull);
    [self.agent sendPhoneHealthWithBatteryLevel:pct charging:charging];
}

#pragma mark - QR & Session Key Pairing

- (void)scanQrCode {
    AVAuthorizationStatus status = [AVCaptureDevice authorizationStatusForMediaType:AVMediaTypeVideo];
    if (status == AVAuthorizationStatusNotDetermined) {
        __weak typeof(self) weakSelf = self;
        [AVCaptureDevice requestAccessForMediaType:AVMediaTypeVideo completionHandler:^(BOOL granted) {
            dispatch_async(dispatch_get_main_queue(), ^{
                BTViewController *strong = weakSelf;
                if (!strong) return;
                if (granted) [strong presentQrScanner];
                else {
                    strong->_mediaVC.connectionLabel.text = @"Camera permission denied for QR scan";
                    [strong->_settingsVC updateConnectionText:@"Camera permission denied" connected:NO];
                }
            });
        }];
        return;
    }
    if (status != AVAuthorizationStatusAuthorized) {
        _mediaVC.connectionLabel.text = @"Enable Camera access in iOS Settings";
        [_settingsVC updateConnectionText:@"Enable Camera access in Settings" connected:NO];
        return;
    }
    [self presentQrScanner];
}

- (void)presentQrScanner {
    BTQrScannerViewController *scanner = [BTQrScannerViewController new];
    __weak typeof(self) weakSelf = self;
    scanner.onCodeScanned = ^(NSString *value) {
        NSURL *url = [NSURL URLWithString:value];
        if (url) [weakSelf handlePairingURL:url];
    };
    UINavigationController *modalNav = [[UINavigationController alloc] initWithRootViewController:scanner];
    [BTTheme applyNativeBarAppearanceToNavigationBar:modalNav.navigationBar];
    modalNav.navigationBar.prefersLargeTitles = NO;
    modalNav.modalPresentationStyle = UIModalPresentationFullScreen;
    [self presentViewController:modalNav animated:YES completion:nil];
}

- (void)handlePairingURL:(NSURL *)url {
    if (!self.isViewLoaded) [self loadViewIfNeeded];
    BTPairingProposal *proposal = [BTPairingProposal parseURI:url];
    if (!proposal) {
        _mediaVC.connectionLabel.text = @"Invalid BackThread QR code";
        [_settingsVC updateConnectionText:@"Invalid QR code" connected:NO];
        return;
    }
    NSString *msg = [NSString stringWithFormat:@"Pair with %@ over pinned TLS Wi-Fi?\n\nVerify check code matches your PC:\n%@", proposal.pcName, proposal.checkCode];
    UIAlertController *confirm = [UIAlertController alertControllerWithTitle:@"Confirm Wi-Fi Pairing"
                                                                     message:msg
                                                              preferredStyle:UIAlertControllerStyleAlert];
    [confirm addAction:[UIAlertAction actionWithTitle:@"Cancel" style:UIAlertActionStyleCancel handler:nil]];
    __weak typeof(self) weakSelf = self;
    [confirm addAction:[UIAlertAction actionWithTitle:@"Confirm & Pair" style:UIAlertActionStyleDefault handler:^(UIAlertAction *a) {
        (void)a;
        BTViewController *strong = weakSelf;
        if (!strong) return;
        NSString *statusMsg = [NSString stringWithFormat:@"Pairing with %@...", proposal.pcName];
        strong->_mediaVC.connectionLabel.text = statusMsg;
        [strong->_settingsVC updateConnectionText:statusMsg connected:NO];
        [strong.agent claimPairingURI:url completion:^(BOOL ok, NSString *message) {
            BTViewController *inner = weakSelf;
            if (!inner) return;
            NSString *doneMsg = message ?: (ok ? @"Paired" : @"Pairing failed");
            inner->_mediaVC.connectionLabel.text = doneMsg;
            if (ok) {
                inner->_mediaVC.statusDot.backgroundColor = [BTTheme accentTeal];
            }
            [inner->_settingsVC updateConnectionText:doneMsg connected:ok];
            [inner refreshAuxiliaryDiagnostics];
        }];
    }]];
    [self presentViewController:confirm animated:YES completion:nil];
}

- (void)pair {
    UIAlertController *alert = [UIAlertController alertControllerWithTitle:@"Provision host key"
                                                                   message:@"Paste the 64-character session key created by BackThread.Host. It activates immediately without restarting."
                                                            preferredStyle:UIAlertControllerStyleAlert];
    [alert addTextFieldWithConfigurationHandler:^(UITextField *f) {
        f.secureTextEntry = YES;
        f.autocorrectionType = UITextAutocorrectionTypeNo;
        f.autocapitalizationType = UITextAutocapitalizationTypeNone;
    }];
    [alert addAction:[UIAlertAction actionWithTitle:@"Cancel" style:UIAlertActionStyleCancel handler:nil]];
    __weak typeof(self) weakSelf = self;
    __weak UIAlertController *weakAlert = alert;
    [alert addAction:[UIAlertAction actionWithTitle:@"Save key" style:UIAlertActionStyleDefault handler:^(UIAlertAction *a) {
        (void)a;
        BTViewController *strong = weakSelf;
        UIAlertController *strongAlert = weakAlert;
        if (!strong || !strongAlert) return;
        NSString *key = [strongAlert.textFields.firstObject.text stringByTrimmingCharactersInSet:NSCharacterSet.whitespaceAndNewlineCharacterSet];
        NSCharacterSet *invalid = [[NSCharacterSet characterSetWithCharactersInString:@"0123456789abcdefABCDEF"] invertedSet];
        if (key.length != 64 || [key rangeOfCharacterFromSet:invalid].location != NSNotFound) {
            strong->_mediaVC.connectionLabel.text = @"Key must contain 64 hex chars";
            [strong->_settingsVC updateConnectionText:@"Key must contain 64 hex chars" connected:NO];
            return;
        }
        NSString *dir = [NSHomeDirectory() stringByAppendingPathComponent:@"Library/BackThread"];
        [[NSFileManager defaultManager] createDirectoryAtPath:dir
                                  withIntermediateDirectories:YES
                                                   attributes:@{NSFileProtectionKey: NSFileProtectionCompleteUntilFirstUserAuthentication}
                                                        error:nil];
        NSString *path = [dir stringByAppendingPathComponent:@"session.key"];
        NSError *error = nil;
        if (![key writeToFile:path atomically:YES encoding:NSASCIIStringEncoding error:&error]) {
            strong->_mediaVC.connectionLabel.text = error.localizedDescription ?: @"Save failed";
            return;
        }
        [[NSFileManager defaultManager] setAttributes:@{
            NSFilePosixPermissions: @0600,
            NSFileProtectionKey: NSFileProtectionCompleteUntilFirstUserAuthentication
        } ofItemAtPath:path error:nil];

        NSMutableData *keyBytes = [NSMutableData dataWithLength:32];
        uint8_t *dst = (uint8_t *)keyBytes.mutableBytes;
        for (NSUInteger i = 0; i < 32; i++) {
            unsigned int byte = 0;
            [[NSScanner scannerWithString:[key substringWithRange:NSMakeRange(i * 2, 2)]] scanHexInt:&byte];
            dst[i] = (uint8_t)byte;
        }
        if (strong.onKeyUpdated) {
            strong.onKeyUpdated(keyBytes);
        } else {
            [strong.agent updateKey:keyBytes];
            [strong.agent start];
        }
        strong->_mediaVC.connectionLabel.text = @"Key saved — waiting for host";
        [strong->_settingsVC updateConnectionText:@"Key saved — waiting for host" connected:NO];
    }]];
    [self presentViewController:alert animated:YES completion:nil];
}

- (void)didReceiveMemoryWarning {
    [super didReceiveMemoryWarning];
    [_mediaVC.nowPlayingView clearArtworkCache];
    [_notificationOverlay clearIconCache];
    if (_events.count > 16) {
        [_events removeObjectsInRange:NSMakeRange(0, _events.count - 16)];
    }
    [self refreshAuxiliaryDiagnostics];
    [_directPlayer handleMemoryPressure];
    self.agent.memoryPressure = YES;
    NSUInteger generation = ++_memoryWarningGeneration;
    __weak typeof(self) weakSelf = self;
    dispatch_after(dispatch_time(DISPATCH_TIME_NOW, 10 * NSEC_PER_SEC), dispatch_get_main_queue(), ^{
        BTViewController *strong = weakSelf;
        if (strong && generation == strong->_memoryWarningGeneration) {
            strong.agent.memoryPressure = NO;
        }
    });
}

@end
