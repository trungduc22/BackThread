#import "BTNowPlayingView.h"
#import "BTTheme.h"
#import <AVFoundation/AVFoundation.h>
#import <AVKit/AVKit.h>
#import <MediaPlayer/MediaPlayer.h>
#import <ImageIO/ImageIO.h>

static BOOL BTIsDarkTrait(UIView * _Nullable view) {
    if (@available(iOS 13.0, *)) {
        UITraitCollection *tc = view ? view.traitCollection : [UITraitCollection currentTraitCollection];
        return tc.userInterfaceStyle == UIUserInterfaceStyleDark;
    }
    return NO;
}

static NSArray<UIColor *> *BTDefaultAmbientColors(BOOL darkMode) {
    if (darkMode) {
        return @[
            [UIColor colorWithRed:0.08 green:0.10 blue:0.16 alpha:1.0],
            [UIColor colorWithRed:0.05 green:0.06 blue:0.10 alpha:1.0],
            [UIColor colorWithRed:0.02 green:0.03 blue:0.05 alpha:1.0]
        ];
    }
    return @[
        [UIColor colorWithRed:0.965 green:0.976 blue:0.996 alpha:1.0],
        [UIColor colorWithRed:0.955 green:0.961 blue:0.976 alpha:1.0],
        [UIColor colorWithRed:0.937 green:0.937 blue:0.957 alpha:1.0]
    ];
}

static UIColor *BTSoftenAmbientColor(CGFloat r, CGFloat g, CGFloat b, CGFloat cap, BOOL darkMode) {
    CGFloat h = 0, s = 0, v = 0, a = 1;
    UIColor *raw = [UIColor colorWithRed:r green:g blue:b alpha:1.0];
    if ([raw getHue:&h saturation:&s brightness:&v alpha:&a]) {
        if (darkMode) {
            s = MIN(s, 0.56);
            v = MAX(0.08, MIN(v * 0.55, cap));
        } else {
            s = MIN(s, 0.14);
            v = MAX(0.91, MIN(0.98, cap));
        }
        return [UIColor colorWithHue:h saturation:s brightness:v alpha:1.0];
    }
    return darkMode
        ? [UIColor colorWithRed:r * 0.40 green:g * 0.40 blue:b * 0.40 alpha:1.0]
        : [UIColor colorWithRed:0.95 green:0.96 blue:0.98 alpha:1.0];
}

static NSArray<UIColor *> *BTExtractThreeColorPalette(UIImage *image, BOOL darkMode) {
    if (!image || !image.CGImage) return BTDefaultAmbientColors(darkMode);
    enum { BTAmbientDim = 16 };
    const size_t dim = BTAmbientDim;
    uint8_t pixels[BTAmbientDim * BTAmbientDim * 4];
    memset(pixels, 0, sizeof(pixels));
    CGColorSpaceRef cs = CGColorSpaceCreateDeviceRGB();
    CGContextRef ctx = CGBitmapContextCreate(pixels, dim, dim, 8, dim * 4, cs, kCGImageAlphaPremultipliedLast | kCGBitmapByteOrder32Big);
    CGColorSpaceRelease(cs);
    if (!ctx) return BTDefaultAmbientColors(darkMode);
    CGContextDrawImage(ctx, CGRectMake(0, 0, dim, dim), image.CGImage);
    CGContextRelease(ctx);

    double rSum[3] = {0}, gSum[3] = {0}, bSum[3] = {0}, cnt[3] = {0};
    for (size_t y = 0; y < dim; y++) {
        size_t band = (y < 5) ? 0 : ((y < 11) ? 1 : 2);
        for (size_t x = 0; x < dim; x++) {
            size_t idx = (y * dim + x) * 4;
            if (pixels[idx + 3] < 64) continue;
            rSum[band] += pixels[idx] / 255.0;
            gSum[band] += pixels[idx + 1] / 255.0;
            bSum[band] += pixels[idx + 2] / 255.0;
            cnt[band] += 1.0;
        }
    }
    NSMutableArray<UIColor *> *colors = [NSMutableArray arrayWithCapacity:3];
    const CGFloat darkCaps[3] = {0.34, 0.24, 0.16};
    const CGFloat lightCaps[3] = {0.97, 0.95, 0.93};
    for (int i = 0; i < 3; i++) {
        if (cnt[i] > 0.5) {
            [colors addObject:BTSoftenAmbientColor(rSum[i] / cnt[i], gSum[i] / cnt[i], bSum[i] / cnt[i], darkMode ? darkCaps[i] : lightCaps[i], darkMode)];
        } else {
            [colors addObject:BTDefaultAmbientColors(darkMode)[i]];
        }
    }
    return [colors copy];
}

static UIImage *BTBatteryGlyphImage(float level, BOOL charging, UIColor *tint) {
    CGSize sz = CGSizeMake(26.0, 13.0);
    UIGraphicsImageRenderer *renderer = [[UIGraphicsImageRenderer alloc] initWithSize:sz];
    return [renderer imageWithActions:^(UIGraphicsImageRendererContext *ctx) {
        CGContextRef c = ctx.CGContext;
        CGRect body = CGRectMake(1.0, 1.5, 21.0, 10.0);
        UIBezierPath *outline = [UIBezierPath bezierPathWithRoundedRect:body cornerRadius:2.5];
        [[tint colorWithAlphaComponent:0.75] setStroke];
        outline.lineWidth = 1.1;
        [outline stroke];

        /* Terminal nub */
        UIBezierPath *nub = [UIBezierPath bezierPathWithRoundedRect:CGRectMake(23.0, 4.5, 2.0, 4.0) cornerRadius:0.8];
        [[tint colorWithAlphaComponent:0.65] setFill];
        [nub fill];

        /* Charge fill inside body */
        float clamped = (level < 0.0f) ? 0.5f : fmaxf(0.05f, fminf(1.0f, level));
        CGFloat fillW = MAX(1.5, (body.size.width - 3.6) * clamped);
        UIColor *fillColor = charging
            ? [BTTheme accentGreen]
            : (clamped <= 0.20f ? [BTTheme accentRed] : [tint colorWithAlphaComponent:0.90]);
        [fillColor setFill];
        UIBezierPath *fillPath = [UIBezierPath bezierPathWithRoundedRect:CGRectMake(body.origin.x + 1.8, body.origin.y + 1.8, fillW, body.size.height - 3.6) cornerRadius:1.2];
        [fillPath fill];

        /* Charging bolt drawn INSIDE the battery glyph */
        if (charging) {
            UIBezierPath *bolt = [UIBezierPath bezierPath];
            [bolt moveToPoint:CGPointMake(12.8, 2.8)];
            [bolt addLineToPoint:CGPointMake(9.4, 6.8)];
            [bolt addLineToPoint:CGPointMake(11.6, 6.8)];
            [bolt addLineToPoint:CGPointMake(10.4, 10.2)];
            [bolt addLineToPoint:CGPointMake(13.8, 6.0)];
            [bolt addLineToPoint:CGPointMake(11.6, 6.0)];
            [bolt closePath];
            [[UIColor whiteColor] setFill];
            [bolt fill];
        }
        (void)c;
    }];
}

static NSString *BTNowStr(id val, NSString *fallback) {
    return [val isKindOfClass:NSString.class] ? val : fallback;
}

static double BTNowNum(id val) {
    return [val isKindOfClass:NSNumber.class] ? [val doubleValue] : 0.0;
}

@implementation BTNowPlayingView {
    CAGradientLayer *_ambientLayer;
    UIView *_dimVeil;
    NSCache<NSString *, NSArray<UIColor *> *> *_paletteCache;

    UIView *_statusStrip;
    UILabel *_clockLabel;
    UILabel *_wifiIndicator;
    UILabel *_btIndicator;
    UIImageView *_batteryIconView;
    UILabel *_batteryPercentLabel;
    NSTimer *_statusTimer;
    NSTimer *_idleDimTimer;
    BOOL _isIdleDimmed;

    /* Generation-aware metadata transition grace period (prevents "Nothing Playing" flashes) */
    NSTimer *_emptyMetadataGraceTimer;
    uint64_t _metadataGeneration;
    NSString *_lastValidTitle;
    NSString *_lastValidArtist;
    NSArray<UIColor *> *_currentAmbientColors;

    UIView *_artShadowContainer;
    UIView *_videoSlotView;
    UIImageView *_artworkView;
    UIImageView *_placeholderGlyph;

    UILabel *_titleLabel;
    UILabel *_artistLabel;
    UILabel *_statusLabel;
    UIActivityIndicatorView *_bufferingSpinner;

    UIButton *_setupButton;

    UIView *_controlsContainer;
    UISlider *_seekSlider;
    UILabel *_elapsedLabel;
    UILabel *_durationLabel;

    UIButton *_prevButton;
    UIButton *_playButton;
    UIButton *_nextButton;

    UIView *_bottomStrip;
    MPVolumeView *_volumeView;
    AVRoutePickerView *_routePicker;
    UIButton *_videoFocusButton;
    UIButton *_returnButton;

    dispatch_queue_t _artQueue;
    NSString *_artworkKey;
    BOOL _isPlaying;
    BOOL _independentMode;
    BOOL _isDisconnected;

    NSTimer *_progressTimer;
    double _anchorPosition;
    double _anchorDuration;
    double _anchorTimestamp;
}

- (instancetype)initWithFrame:(CGRect)frame {
    if ((self = [super initWithFrame:frame])) {
        self.backgroundColor = [BTTheme canvasColor];
        _artQueue = dispatch_queue_create("app.backthread.artwork.decode", DISPATCH_QUEUE_SERIAL);
        _paletteCache = [NSCache new];
        _paletteCache.countLimit = 24;
        _isDisconnected = YES;

        /* Three-color soft ambient gradient driven by artwork palette */
        _ambientLayer = [CAGradientLayer layer];
        _ambientLayer.startPoint = CGPointMake(0.0, 0.0);
        _ambientLayer.endPoint = CGPointMake(1.0, 1.0);
        _ambientLayer.locations = @[@0.0, @0.52, @1.0];
        NSArray<UIColor *> *defaults = BTDefaultAmbientColors(BTIsDarkTrait(self));
        _currentAmbientColors = defaults;
        _ambientLayer.colors = @[(id)defaults[0].CGColor, (id)defaults[1].CGColor, (id)defaults[2].CGColor];
        [self.layer insertSublayer:_ambientLayer atIndex:0];

        /* Subtle veil for 3.5s idle dimming (preserves faint 3-color ambient; never touches system brightness) */
        _dimVeil = [UIView new];
        _dimVeil.backgroundColor = [UIColor blackColor];
        _dimVeil.alpha = 0.0;
        _dimVeil.userInteractionEnabled = NO;
        [self addSubview:_dimVeil];

        /* Compact modern iOS-inspired status strip (public APIs only; never duplicates system status bar) */
        _statusStrip = [UIView new];
        _statusStrip.userInteractionEnabled = NO;
        [self addSubview:_statusStrip];

        _clockLabel = [UILabel new];
        _clockLabel.font = [UIFont monospacedDigitSystemFontOfSize:16.5 weight:UIFontWeightSemibold];
        _clockLabel.textColor = [BTTheme textPrimary];
        [_statusStrip addSubview:_clockLabel];

        _wifiIndicator = [UILabel new];
        _wifiIndicator.font = [UIFont systemFontOfSize:11.0 weight:UIFontWeightSemibold];
        _wifiIndicator.textColor = [BTTheme textSecondary];
        _wifiIndicator.text = @"";
        [_statusStrip addSubview:_wifiIndicator];

        _btIndicator = [UILabel new];
        _btIndicator.font = [UIFont systemFontOfSize:11.0 weight:UIFontWeightSemibold];
        _btIndicator.textColor = [BTTheme systemTintColor];
        _btIndicator.text = @"BT";
        _btIndicator.hidden = YES;
        [_statusStrip addSubview:_btIndicator];

        _batteryIconView = [UIImageView new];
        _batteryIconView.contentMode = UIViewContentModeScaleAspectFit;
        [_statusStrip addSubview:_batteryIconView];

        _batteryPercentLabel = [UILabel new];
        _batteryPercentLabel.font = [UIFont monospacedDigitSystemFontOfSize:11.0 weight:UIFontWeightMedium];
        _batteryPercentLabel.textColor = [BTTheme textSecondary];
        [_statusStrip addSubview:_batteryPercentLabel];

        UIDevice.currentDevice.batteryMonitoringEnabled = YES;

        /* Album artwork / compact video container */
        _artShadowContainer = [UIView new];
        _artShadowContainer.backgroundColor = [UIColor clearColor];
        _artShadowContainer.layer.shadowColor = [UIColor blackColor].CGColor;
        _artShadowContainer.layer.shadowOpacity = 0.24f;
        _artShadowContainer.layer.shadowRadius = 16.0;
        _artShadowContainer.layer.shadowOffset = CGSizeMake(0.0, 8.0);
        [self addSubview:_artShadowContainer];

        _videoSlotView = [UIView new];
        _videoSlotView.backgroundColor = [BTTheme surfaceColor];
        _videoSlotView.layer.cornerRadius = 12.0;
        _videoSlotView.layer.borderWidth = 1.0 / UIScreen.mainScreen.scale;
        _videoSlotView.layer.borderColor = [BTTheme hairlineColor].CGColor;
        _videoSlotView.clipsToBounds = YES;
        [_artShadowContainer addSubview:_videoSlotView];

        _artworkView = [UIImageView new];
        _artworkView.backgroundColor = [UIColor clearColor];
        _artworkView.contentMode = UIViewContentModeScaleAspectFill;
        _artworkView.clipsToBounds = YES;
        _artworkView.userInteractionEnabled = YES;
        [_videoSlotView addSubview:_artworkView];

        _placeholderGlyph = [[UIImageView alloc] initWithImage:[BTTheme glyphNamed:@"music" size:44.0]];
        _placeholderGlyph.tintColor = [BTTheme textMuted];
        _placeholderGlyph.contentMode = UIViewContentModeCenter;
        [_videoSlotView addSubview:_placeholderGlyph];

        /* Typography: clean Apple-native hierarchy, zero promotional labels */
        _titleLabel = [UILabel new];
        _titleLabel.font = [BTTheme dynamicFontForTextStyle:UIFontTextStyleTitle2 weight:UIFontWeightBold maxPointSize:26.0];
        _titleLabel.textColor = [BTTheme textPrimary];
        _titleLabel.numberOfLines = 2;
        _titleLabel.lineBreakMode = NSLineBreakByTruncatingTail;
        _titleLabel.text = @"Not Connected";
        [self addSubview:_titleLabel];

        _artistLabel = [UILabel new];
        _artistLabel.font = [BTTheme dynamicFontForTextStyle:UIFontTextStyleBody weight:UIFontWeightRegular maxPointSize:18.0];
        _artistLabel.textColor = [BTTheme textSecondary];
        _artistLabel.numberOfLines = 2;
        _artistLabel.lineBreakMode = NSLineBreakByTruncatingTail;
        _artistLabel.text = @"Connect over USB or pair over Wi-Fi in Settings.";
        [self addSubview:_artistLabel];

        _statusLabel = [UILabel new];
        _statusLabel.font = [BTTheme dynamicFontForTextStyle:UIFontTextStyleFootnote weight:UIFontWeightMedium maxPointSize:14.0];
        _statusLabel.textColor = [BTTheme textMuted];
        _statusLabel.numberOfLines = 1;
        _statusLabel.lineBreakMode = NSLineBreakByTruncatingTail;
        _statusLabel.text = @"";
        [self addSubview:_statusLabel];

        if (@available(iOS 13.0, *)) {
            _bufferingSpinner = [[UIActivityIndicatorView alloc] initWithActivityIndicatorStyle:UIActivityIndicatorViewStyleMedium];
        } else {
#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Wdeprecated-declarations"
            _bufferingSpinner = [[UIActivityIndicatorView alloc] initWithActivityIndicatorStyle:UIActivityIndicatorViewStyleGray];
#pragma clang diagnostic pop
        }
        _bufferingSpinner.hidesWhenStopped = YES;
        [self addSubview:_bufferingSpinner];

        _setupButton = [BTTheme primaryButtonWithTitle:@"Open Settings & Pairing" target:self action:@selector(openSettingsTapped)];
        _setupButton.hidden = NO;
        [self addSubview:_setupButton];

        /* Scrubber + Transport controls */
        _controlsContainer = [UIView new];
        _controlsContainer.hidden = YES;
        [self addSubview:_controlsContainer];

        _seekSlider = [UISlider new];
        _seekSlider.enabled = NO;
        _seekSlider.minimumTrackTintColor = [BTTheme systemTintColor];
        _seekSlider.maximumTrackTintColor = [BTTheme pillColor];
        [_seekSlider setThumbImage:[self smallThumbImage] forState:UIControlStateNormal];
        [_seekSlider addTarget:self action:@selector(commitSeek)
              forControlEvents:UIControlEventTouchUpInside | UIControlEventTouchUpOutside | UIControlEventTouchCancel];
        [_controlsContainer addSubview:_seekSlider];

        _elapsedLabel = [UILabel new];
        _elapsedLabel.font = [UIFont monospacedDigitSystemFontOfSize:11.0 weight:UIFontWeightMedium];
        _elapsedLabel.textColor = [BTTheme textSecondary];
        _elapsedLabel.text = @"0:00";
        [_controlsContainer addSubview:_elapsedLabel];

        _durationLabel = [UILabel new];
        _durationLabel.font = [UIFont monospacedDigitSystemFontOfSize:11.0 weight:UIFontWeightMedium];
        _durationLabel.textColor = [BTTheme textSecondary];
        _durationLabel.textAlignment = NSTextAlignmentRight;
        _durationLabel.text = @"0:00";
        [_controlsContainer addSubview:_durationLabel];

        _prevButton = [UIButton buttonWithType:UIButtonTypeSystem];
        [_prevButton setImage:[BTTheme glyphNamed:@"previous" size:24.0] forState:UIControlStateNormal];
        _prevButton.tintColor = [BTTheme textPrimary];
        _prevButton.accessibilityLabel = @"Previous track";
        [_prevButton addTarget:self action:@selector(prevTapped) forControlEvents:UIControlEventTouchUpInside];
        [_controlsContainer addSubview:_prevButton];

        _playButton = [UIButton buttonWithType:UIButtonTypeSystem];
        [_playButton setImage:[BTTheme glyphNamed:@"play" size:28.0] forState:UIControlStateNormal];
        _playButton.tintColor = [BTTheme textPrimary];
        _playButton.backgroundColor = [BTTheme pillColor];
        _playButton.layer.cornerRadius = 28.0;
        _playButton.accessibilityLabel = @"Play";
        [_playButton addTarget:self action:@selector(playTapped) forControlEvents:UIControlEventTouchUpInside];
        [_controlsContainer addSubview:_playButton];

        _nextButton = [UIButton buttonWithType:UIButtonTypeSystem];
        [_nextButton setImage:[BTTheme glyphNamed:@"next" size:24.0] forState:UIControlStateNormal];
        _nextButton.tintColor = [BTTheme textPrimary];
        _nextButton.accessibilityLabel = @"Next track";
        [_nextButton addTarget:self action:@selector(nextTapped) forControlEvents:UIControlEventTouchUpInside];
        [_controlsContainer addSubview:_nextButton];
        _prevButton.enabled = _playButton.enabled = _nextButton.enabled = NO;

        /* Bottom audio route + PiP strip */
        _bottomStrip = [UIView new];
        [self addSubview:_bottomStrip];

        _volumeView = [[MPVolumeView alloc] initWithFrame:CGRectZero];
        _volumeView.tintColor = [BTTheme textPrimary];
        [_bottomStrip addSubview:_volumeView];

        _routePicker = [[AVRoutePickerView alloc] initWithFrame:CGRectZero];
        _routePicker.tintColor = [BTTheme textSecondary];
        _routePicker.activeTintColor = [BTTheme systemTintColor];
        [_bottomStrip addSubview:_routePicker];

        _videoFocusButton = [BTTheme primaryButtonWithTitle:@"Open PiP" target:self action:@selector(openVideoFocus)];
        _videoFocusButton.hidden = YES;
        [_bottomStrip addSubview:_videoFocusButton];

        _returnButton = [BTTheme pillButtonWithTitle:@"Return to PC" target:self action:@selector(returnToWindows)];
        _returnButton.hidden = YES;
        [_bottomStrip addSubview:_returnButton];

        __weak typeof(self) weakSelf = self;
        _progressTimer = [NSTimer scheduledTimerWithTimeInterval:0.5 repeats:YES block:^(NSTimer *timer) {
            (void)timer;
            [weakSelf interpolateTimeline];
        }];
        _statusTimer = [NSTimer scheduledTimerWithTimeInterval:15.0 repeats:YES block:^(NSTimer *timer) {
            (void)timer;
            [weakSelf refreshStatusStrip];
        }];
        [self refreshStatusStrip];
        [self resetIdleDimTimer];
    }
    return self;
}

- (void)dealloc {
    [_progressTimer invalidate];
    [_statusTimer invalidate];
    [_idleDimTimer invalidate];
    [_emptyMetadataGraceTimer invalidate];
}

- (UIView *)hitTest:(CGPoint)point withEvent:(UIEvent *)event {
    if (CGRectContainsPoint(self.bounds, point)) {
        [self resetIdleDimTimer];
    }
    return [super hitTest:point withEvent:event];
}

- (void)resetIdleDimTimer {
    [_idleDimTimer invalidate];
    _idleDimTimer = nil;
    if (_isIdleDimmed) {
        [self applyIdleDimState:NO];
    }
    /* Only dim after inactivity when docked in landscape; keep handheld portrait crisp */
    if (self.bounds.size.width <= self.bounds.size.height) {
        return;
    }
    __weak typeof(self) weakSelf = self;
    _idleDimTimer = [NSTimer scheduledTimerWithTimeInterval:3.5 repeats:NO block:^(NSTimer *timer) {
        (void)timer;
        [weakSelf applyIdleDimState:YES];
    }];
}

- (void)applyIdleDimState:(BOOL)dimmed {
    if (_isIdleDimmed == dimmed) return;
    _isIdleDimmed = dimmed;

    [_dimVeil.layer removeAllAnimations];
    [_controlsContainer.layer removeAllAnimations];
    [_bottomStrip.layer removeAllAnimations];
    [_statusStrip.layer removeAllAnimations];

    void (^changes)(void) = ^{
        BOOL dark = BTIsDarkTrait(self);
        self->_dimVeil.alpha = dimmed ? (dark ? 0.34 : 0.12) : 0.0;
        self->_controlsContainer.alpha = dimmed ? 0.44 : 1.0;
        self->_bottomStrip.alpha = dimmed ? 0.36 : 1.0;
        self->_statusStrip.alpha = dimmed ? 0.62 : 1.0;
        self->_titleLabel.alpha = dimmed ? 0.82 : 1.0;
        self->_artistLabel.alpha = dimmed ? 0.68 : 1.0;
    };

    if (UIAccessibilityIsReduceMotionEnabled()) {
        changes();
    } else {
        NSTimeInterval dur = dimmed ? 0.85 : 0.22;
        [UIView animateWithDuration:dur
                              delay:0.0
                            options:UIViewAnimationOptionBeginFromCurrentState | UIViewAnimationOptionAllowUserInteraction
                         animations:changes
                         completion:nil];
    }
}

- (void)refreshStatusStrip {
    static NSDateFormatter *fmt = nil;
    static dispatch_once_t onceToken;
    dispatch_once(&onceToken, ^{
        fmt = [NSDateFormatter new];
        fmt.dateFormat = @"HH:mm";
    });
    _clockLabel.text = [fmt stringFromDate:[NSDate date]];

    /* Bluetooth indicator only when a real public AVAudioSession Bluetooth route is active */
    BOOL hasBt = NO;
    for (AVAudioSessionPortDescription *outPort in AVAudioSession.sharedInstance.currentRoute.outputs) {
        if ([outPort.portType isEqualToString:AVAudioSessionPortBluetoothA2DP] ||
            [outPort.portType isEqualToString:AVAudioSessionPortBluetoothHFP] ||
            [outPort.portType isEqualToString:AVAudioSessionPortBluetoothLE]) {
            hasBt = YES;
            break;
        }
    }
    _btIndicator.hidden = !hasBt;
    _wifiIndicator.text = _isDisconnected ? @"" : @"Wi-Fi";

    float level = UIDevice.currentDevice.batteryLevel;
    UIDeviceBatteryState st = UIDevice.currentDevice.batteryState;
    BOOL charging = (st == UIDeviceBatteryStateCharging || st == UIDeviceBatteryStateFull);
    _batteryIconView.image = BTBatteryGlyphImage(level, charging, [BTTheme textPrimary]);
    _batteryPercentLabel.text = (level >= 0.0f) ? [NSString stringWithFormat:@"%d%%", (int)lroundf(level * 100.0f)] : @"";
    [self setNeedsLayout];
}

- (void)applyAmbientColors:(NSArray<UIColor *> *)colors {
    if (colors.count < 3) colors = BTDefaultAmbientColors(BTIsDarkTrait(self));
    if (_currentAmbientColors && [_currentAmbientColors isEqualToArray:colors]) return;
    _currentAmbientColors = [colors copy];
    NSArray *cgColors = @[(id)colors[0].CGColor, (id)colors[1].CGColor, (id)colors[2].CGColor];
    if (UIAccessibilityIsReduceMotionEnabled()) {
        [_ambientLayer removeAnimationForKey:@"ambientColors"];
        [CATransaction begin];
        [CATransaction setDisableActions:YES];
        _ambientLayer.colors = cgColors;
        [CATransaction commit];
        return;
    }
    NSArray *fromColors = _ambientLayer.presentationLayer ? _ambientLayer.presentationLayer.colors : _ambientLayer.colors;
    [_ambientLayer removeAnimationForKey:@"ambientColors"];
    CABasicAnimation *anim = [CABasicAnimation animationWithKeyPath:@"colors"];
    anim.fromValue = fromColors;
    anim.toValue = cgColors;
    anim.duration = 1.05;
    anim.timingFunction = [CAMediaTimingFunction functionWithName:kCAMediaTimingFunctionEaseInEaseOut];
    _ambientLayer.colors = cgColors;
    [_ambientLayer addAnimation:anim forKey:@"ambientColors"];
}

- (void)setLabel:(UILabel *)label textSmoothly:(NSString *)newText {
    NSString *target = newText ?: @"";
    if ([label.text isEqualToString:target]) return;
    if (UIAccessibilityIsReduceMotionEnabled() || !label.window) {
        label.text = target;
        return;
    }
    [UIView transitionWithView:label
                      duration:0.22
                       options:UIViewAnimationOptionTransitionCrossDissolve | UIViewAnimationOptionAllowUserInteraction
                    animations:^{ label.text = target; }
                    completion:nil];
}

- (UIImage *)smallThumbImage {
    CGSize sz = CGSizeMake(12.0, 12.0);
    UIGraphicsImageRenderer *r = [[UIGraphicsImageRenderer alloc] initWithSize:sz];
    UIColor *fill = [BTTheme textPrimary];
    return [r imageWithActions:^(UIGraphicsImageRendererContext *ctx) {
        [fill setFill];
        CGContextFillEllipseInRect(ctx.CGContext, CGRectMake(1.0, 1.0, 10.0, 10.0));
    }];
}

- (void)layoutSubviews {
    [super layoutSubviews];

    [CATransaction begin];
    [CATransaction setDisableActions:YES];
    _ambientLayer.frame = self.bounds;
    [CATransaction commit];
    _dimVeil.frame = self.bounds;

    UIEdgeInsets safe = self.safeAreaInsets;
    CGFloat w = self.bounds.size.width;
    CGFloat h = self.bounds.size.height;
    CGFloat padX = MAX(20.0, MAX(safe.left, safe.right) + 16.0);
    BOOL landscape = w > h;

    /* Portrait keeps native iOS status bar; landscape desk dock hides system status bar and shows HUD strip */
    _statusStrip.hidden = !landscape;
    if (!landscape && _isIdleDimmed) {
        [self applyIdleDimState:NO];
    }

    if (landscape) {
        CGFloat reservedLeading = MAX(safe.left + 150.0, 150.0);
        CGFloat trailingMargin = MAX(20.0, safe.right + 16.0);
        CGFloat maxStatusW = MAX(120.0, w - reservedLeading - trailingMargin);
        CGFloat clockSize = 16.0;
        _clockLabel.font = [UIFont monospacedDigitSystemFontOfSize:clockSize weight:UIFontWeightSemibold];

        _statusStrip.frame = CGRectMake(w - trailingMargin - maxStatusW, safe.top + 9.0, maxStatusW, 34.0);
        CGSize clkSz = [_clockLabel sizeThatFits:CGSizeMake(72.0, 26.0)];
        CGFloat clkW = ceil(clkSz.width);
        CGSize wifiSz = [_wifiIndicator sizeThatFits:CGSizeMake(44.0, 20.0)];
        CGFloat wifiW = (_wifiIndicator.text.length > 0) ? ceil(wifiSz.width) : 0.0;
        CGFloat btW = _btIndicator.hidden ? 0.0 : 18.0;
        CGSize pctSz = [_batteryPercentLabel sizeThatFits:CGSizeMake(44.0, 20.0)];
        CGFloat pctW = (_batteryPercentLabel.text.length > 0) ? ceil(pctSz.width) : 0.0;
        CGFloat batW = 26.0;

        BOOL showPct = (pctW > 1.0);
        BOOL showWifi = (wifiW > 1.0);
        CGFloat needed = clkW + 10.0 + (showWifi ? wifiW + 7.0 : 0.0) + (btW > 0 ? btW + 6.0 : 0.0) + batW + (showPct ? 4.0 + pctW : 0.0);
        if (needed > maxStatusW && showPct) {
            showPct = NO;
            needed -= (4.0 + pctW);
        }
        if (needed > maxStatusW && showWifi) {
            showWifi = NO;
        }

        CGFloat sx = maxStatusW;
        if (showPct) {
            sx -= pctW;
            _batteryPercentLabel.frame = CGRectMake(sx, 7.0, pctW, 20.0);
            _batteryPercentLabel.hidden = NO;
            sx -= 4.0;
        } else {
            _batteryPercentLabel.frame = CGRectZero;
            _batteryPercentLabel.hidden = YES;
        }
        sx -= batW;
        _batteryIconView.frame = CGRectMake(sx, 10.5, batW, 13.0);
        sx -= 7.0;
        if (btW > 0.0) {
            sx -= btW;
            _btIndicator.frame = CGRectMake(sx, 7.0, btW, 20.0);
            sx -= 6.0;
        } else {
            _btIndicator.frame = CGRectZero;
        }
        if (showWifi) {
            sx -= wifiW;
            _wifiIndicator.frame = CGRectMake(sx, 7.0, wifiW, 20.0);
            _wifiIndicator.hidden = NO;
            sx -= 10.0;
        } else {
            _wifiIndicator.frame = CGRectZero;
            _wifiIndicator.hidden = YES;
        }
        sx -= clkW;
        _clockLabel.frame = CGRectMake(MAX(0.0, sx), 4.0, clkW, 26.0);
    }

    /* Clean header spacing: single 56pt header row in both portrait and landscape */
    CGFloat topY = safe.top + 56.0;
    CGFloat bottomY = h - MAX(14.0, safe.bottom + 10.0);
    CGFloat usableW = MAX(200.0, w - padX * 2.0);
    CGFloat usableH = MAX(180.0, bottomY - topY);

    CGFloat stripH = 44.0;
    CGFloat contentH = MAX(120.0, usableH - stripH - 12.0);

    if (landscape) {
        /* Refined side-by-side landscape layout: ~18% smaller preview footprint, improved breathing room */
        CGFloat artSide = floor(MIN(contentH * 0.82, usableW * 0.29));
        artSide = MAX(108.0, MIN(artSide, 212.0));
        CGFloat artY = topY + floor((contentH - artSide) * 0.5);
        _artShadowContainer.frame = CGRectMake(padX, artY, artSide, artSide);

        CGFloat rightX = padX + artSide + 22.0;
        CGFloat rightW = MAX(180.0, padX + usableW - rightX);

        CGFloat curY = topY + 4.0;
        CGSize titleSz = [_titleLabel sizeThatFits:CGSizeMake(rightW, 60.0)];
        CGFloat titleH = MIN(60.0, MAX(26.0, ceil(titleSz.height)));
        _titleLabel.textAlignment = NSTextAlignmentLeft;
        _titleLabel.frame = CGRectMake(rightX, curY, rightW, titleH);
        curY += titleH + 4.0;

        CGSize artistSz = [_artistLabel sizeThatFits:CGSizeMake(rightW, 44.0)];
        CGFloat artistH = MIN(44.0, MAX(20.0, ceil(artistSz.height)));
        _artistLabel.textAlignment = NSTextAlignmentLeft;
        _artistLabel.frame = CGRectMake(rightX, curY, rightW, artistH);
        curY += artistH + 4.0;

        CGFloat spinnerOffset = _bufferingSpinner.isAnimating ? 24.0 : 0.0;
        _bufferingSpinner.center = CGPointMake(rightX + 10.0, curY + 10.0);
        _statusLabel.textAlignment = NSTextAlignmentLeft;
        _statusLabel.frame = CGRectMake(rightX + spinnerOffset, curY, rightW - spinnerOffset, 20.0);
        curY += 26.0;

        _setupButton.frame = CGRectMake(rightX, curY + 6.0, MIN(240.0, rightW), 44.0);

        CGFloat ctrlH = 104.0;
        CGFloat ctrlY = MAX(curY, topY + contentH - ctrlH);
        _controlsContainer.frame = CGRectMake(rightX, ctrlY, rightW, ctrlH);
    } else {
        /* Centered Apple Music-inspired portrait layout (fits iPhone 6 375x667 without clipping) */
        CGFloat reservedBelow = _isDisconnected ? 176.0 : 228.0;
        CGFloat maxArt = MIN(usableW - 24.0, contentH - reservedBelow);
        CGFloat artSide = floor(MAX(128.0, MIN(maxArt, 280.0)));
        CGFloat artX = floor((w - artSide) * 0.5);
        _artShadowContainer.frame = CGRectMake(artX, topY + 6.0, artSide, artSide);

        CGFloat curY = CGRectGetMaxY(_artShadowContainer.frame) + 20.0;
        CGSize titleSz = [_titleLabel sizeThatFits:CGSizeMake(usableW, 60.0)];
        CGFloat titleH = MIN(60.0, MAX(26.0, ceil(titleSz.height)));
        _titleLabel.textAlignment = NSTextAlignmentLeft;
        _titleLabel.frame = CGRectMake(padX, curY, usableW, titleH);
        curY += titleH + 4.0;

        CGSize artistSz = [_artistLabel sizeThatFits:CGSizeMake(usableW, 44.0)];
        CGFloat artistH = MIN(44.0, MAX(20.0, ceil(artistSz.height)));
        _artistLabel.textAlignment = NSTextAlignmentLeft;
        _artistLabel.frame = CGRectMake(padX, curY, usableW, artistH);
        curY += artistH + 4.0;

        CGFloat spinnerOffset = _bufferingSpinner.isAnimating ? 24.0 : 0.0;
        _bufferingSpinner.center = CGPointMake(padX + 10.0, curY + 10.0);
        _statusLabel.textAlignment = NSTextAlignmentLeft;
        _statusLabel.frame = CGRectMake(padX + spinnerOffset, curY, usableW - spinnerOffset, 20.0);
        curY += 26.0;

        _setupButton.frame = CGRectMake(padX, curY + 8.0, usableW, 44.0);

        CGFloat ctrlH = 108.0;
        CGFloat ctrlY = MAX(curY + 4.0, bottomY - stripH - 12.0 - ctrlH);
        _controlsContainer.frame = CGRectMake(padX, ctrlY, usableW, ctrlH);
    }

    _videoSlotView.frame = _artShadowContainer.bounds;
    _artworkView.frame = _videoSlotView.bounds;
    _placeholderGlyph.frame = _videoSlotView.bounds;

    /* Layout controlsContainer internals */
    CGFloat cw = _controlsContainer.bounds.size.width;
    _seekSlider.frame = CGRectMake(0.0, 0.0, cw, 28.0);
    _elapsedLabel.frame = CGRectMake(0.0, 26.0, cw * 0.5, 16.0);
    _durationLabel.frame = CGRectMake(cw * 0.5, 26.0, cw * 0.5, 16.0);

    CGFloat btnY = 48.0;
    CGFloat playD = 56.0;
    CGFloat sideD = 44.0;
    CGFloat centerX = floor(cw * 0.5);
    _playButton.frame = CGRectMake(centerX - playD * 0.5, btnY, playD, playD);
    _playButton.layer.cornerRadius = playD * 0.5;
    _prevButton.frame = CGRectMake(CGRectGetMinX(_playButton.frame) - 24.0 - sideD, btnY + (playD - sideD) * 0.5, sideD, sideD);
    _nextButton.frame = CGRectMake(CGRectGetMaxX(_playButton.frame) + 24.0, btnY + (playD - sideD) * 0.5, sideD, sideD);

    /* Bottom strip: Volume + AirPlay Route Picker + contextual PiP buttons */
    _bottomStrip.frame = CGRectMake(padX, bottomY - stripH, usableW, stripH);
    CGFloat rightEdge = usableW;
    if (!_returnButton.hidden) {
        CGFloat rw = 114.0;
        _returnButton.frame = CGRectMake(rightEdge - rw, 0.0, rw, 40.0);
        rightEdge -= (rw + 8.0);
    }
    if (!_videoFocusButton.hidden) {
        CGFloat vw = 96.0;
        _videoFocusButton.frame = CGRectMake(rightEdge - vw, 0.0, vw, 40.0);
        rightEdge -= (vw + 8.0);
    }
    CGFloat routeSz = 36.0;
    _routePicker.frame = CGRectMake(rightEdge - routeSz, 4.0, routeSz, routeSz);
    rightEdge -= (routeSz + 12.0);
    _volumeView.frame = CGRectMake(0.0, 10.0, MAX(80.0, rightEdge), 28.0);
}

#pragma mark - State Updates

- (void)updateWithHostMediaState:(NSDictionary *)hostState
                  playerSnapshot:(NSDictionary *)playerSnapshot
                     embedActive:(BOOL)embedActive
                     focusPolicy:(NSString *)focusPolicy
                       connected:(BOOL)connected {
    (void)focusPolicy;
    NSDictionary *host = [hostState isKindOfClass:NSDictionary.class] ? hostState : @{};
    NSDictionary *session = [host[@"session"] isKindOfClass:NSDictionary.class] ? host[@"session"] : @{};
    NSDictionary *snap = [playerSnapshot isKindOfClass:NSDictionary.class] ? playerSnapshot : @{};

    BOOL independent = [snap[@"independentActive"] boolValue] || embedActive;
    _independentMode = independent;
    _isDisconnected = (!connected && !independent);

    NSString *stage = BTNowStr(snap[@"stage"], BTNowStr(host[@"stage"], @""));
    NSString *errorText = BTNowStr(snap[@"error"], @"");
    BOOL buffering = [stage isEqualToString:@"connecting"] || [stage isEqualToString:@"buffering"];

    if (buffering) {
        [_bufferingSpinner startAnimating];
    } else {
        [_bufferingSpinner stopAnimating];
    }

    if (_isDisconnected) {
        [_emptyMetadataGraceTimer invalidate];
        _emptyMetadataGraceTimer = nil;
        _metadataGeneration++;
        _lastValidTitle = nil;
        _lastValidArtist = nil;
        [self setLabel:_titleLabel textSmoothly:@"Not Connected"];
        [self setLabel:_artistLabel textSmoothly:@"Connect over USB or pair over Wi-Fi in Settings."];
        _statusLabel.text = @"";
        _statusLabel.textColor = [BTTheme textMuted];
        _setupButton.hidden = NO;
        _controlsContainer.hidden = YES;
        _videoFocusButton.hidden = YES;
        _returnButton.hidden = YES;
        [self updateArtworkBase64:nil forceReset:YES];
        [self refreshStatusStrip];
        [self setNeedsLayout];
        return;
    }

    _setupButton.hidden = YES;
    _controlsContainer.hidden = NO;

    NSString *title = independent ? BTNowStr(snap[@"title"], @"External PiP") : BTNowStr(session[@"title"], @"");
    NSString *artist = independent ? BTNowStr(snap[@"artist"], @"Playing on iPhone") : BTNowStr(session[@"artist"], @"");
    NSString *source = independent ? @"iPhone" : [self cleanSourceName:BTNowStr(session[@"source"], @"")];
    BOOL hasSession = title.length > 0;

    if (hasSession) {
        [_emptyMetadataGraceTimer invalidate];
        _emptyMetadataGraceTimer = nil;
        _metadataGeneration++;
        NSString *artistLine = artist.length
            ? (source.length ? [NSString stringWithFormat:@"%@ · %@", artist, source] : artist)
            : (source.length ? source : @"PC Media");
        _lastValidTitle = [title copy];
        _lastValidArtist = [artistLine copy];
        [self setLabel:_titleLabel textSmoothly:title];
        [self setLabel:_artistLabel textSmoothly:artistLine];
    } else if (_lastValidTitle.length > 0) {
        /* Presentation-only 420ms grace period: keep previous title, artist & ambient palette intact
           while switching tracks/videos so "Nothing Playing" never flashes between Video A and Video B. */
        if (!_emptyMetadataGraceTimer) {
            uint64_t expectedGen = _metadataGeneration;
            __weak typeof(self) weakSelf = self;
            _emptyMetadataGraceTimer = [NSTimer scheduledTimerWithTimeInterval:0.42 repeats:NO block:^(NSTimer *timer) {
                (void)timer;
                BTNowPlayingView *strong = weakSelf;
                if (!strong || strong->_metadataGeneration != expectedGen) return;
                strong->_emptyMetadataGraceTimer = nil;
                strong->_lastValidTitle = nil;
                strong->_lastValidArtist = nil;
                [strong setLabel:strong->_titleLabel textSmoothly:@"Nothing Playing"];
                [strong setLabel:strong->_artistLabel textSmoothly:@"Start music or video on your PC."];
                [strong updateArtworkBase64:nil forceReset:YES];
                [strong setNeedsLayout];
            }];
        }
    } else {
        [self setLabel:_titleLabel textSmoothly:@"Nothing Playing"];
        [self setLabel:_artistLabel textSmoothly:@"Start music or video on your PC."];
    }

    if (errorText.length) {
        _statusLabel.text = errorText;
        _statusLabel.textColor = [BTTheme accentRed];
    } else if (buffering) {
        _statusLabel.text = @"Buffering…";
        _statusLabel.textColor = [BTTheme textSecondary];
    } else if (independent) {
        _statusLabel.text = [BTTheme displayModeName:BTNowStr(snap[@"mode"], @"DirectInternet")];
        _statusLabel.textColor = [BTTheme systemTintColor];
    } else {
        _statusLabel.text = @"";
        _statusLabel.textColor = [BTTheme textMuted];
    }

    BOOL playing = independent
        ? [snap[@"isPlaying"] boolValue]
        : [BTNowStr(session[@"state"], @"") isEqualToString:@"Playing"];
    _isPlaying = playing;

    [_playButton setImage:[BTTheme glyphNamed:(playing ? @"pause" : @"play") size:28.0] forState:UIControlStateNormal];
    _playButton.accessibilityLabel = playing ? @"Pause" : @"Play";
    _playButton.enabled = hasSession || independent;
    _prevButton.enabled = !independent && [session[@"canPrevious"] boolValue];
    _nextButton.enabled = !independent && [session[@"canNext"] boolValue];

    double pos = independent ? BTNowNum(snap[@"positionSeconds"]) : BTNowNum(session[@"positionSeconds"]);
    double dur = independent ? BTNowNum(snap[@"durationSeconds"]) : BTNowNum(session[@"durationSeconds"]);
    BOOL canSeek = independent ? (dur > 0.5) : ([session[@"canSeek"] boolValue] && dur > 0.5);

    _anchorPosition = pos;
    _anchorDuration = dur;
    _anchorTimestamp = CACurrentMediaTime();

    if (!_seekSlider.tracking) {
        _seekSlider.maximumValue = (float)MAX(1.0, dur);
        _seekSlider.value = (float)MIN(MAX(0.0, pos), MAX(1.0, dur));
    }
    _seekSlider.enabled = canSeek;
    _elapsedLabel.text = [BTTheme formatDuration:pos];
    _durationLabel.text = dur > 0.5 ? [BTTheme formatDuration:dur] : @"—:—";

    BOOL hasVideo = [snap[@"readyForDisplay"] boolValue] || [snap[@"videoWidth"] intValue] > 0;
    _videoFocusButton.hidden = !(independent && hasVideo && !embedActive);
    _returnButton.hidden = !independent;

    NSString *artB64 = [session[@"artworkBase64"] isKindOfClass:NSString.class] ? session[@"artworkBase64"] : nil;
    [self updateArtworkBase64:artB64 forceReset:NO];
    [self refreshStatusStrip];
    [self setNeedsLayout];
}

- (void)interpolateTimeline {
    if (!_isPlaying || _anchorDuration <= 0.5 || _seekSlider.tracking) return;
    double elapsed = MAX(0.0, MIN(4.0, CACurrentMediaTime() - _anchorTimestamp));
    double pos = MIN(_anchorDuration, _anchorPosition + elapsed);
    _seekSlider.value = (float)pos;
    _elapsedLabel.text = [BTTheme formatDuration:pos];
}

- (void)updateArtworkBase64:(NSString *)b64 forceReset:(BOOL)forceReset {
    if (!b64.length) {
        /* Never flash default/black palette during an active track transition while waiting for Video B's artwork. */
        if (!forceReset && (_lastValidTitle.length > 0 || _emptyMetadataGraceTimer != nil)) {
            return;
        }
        if (_artworkKey != nil || forceReset) {
            _artworkKey = nil;
            _artworkView.image = nil;
            _placeholderGlyph.hidden = NO;
            [self applyAmbientColors:BTDefaultAmbientColors(BTIsDarkTrait(self))];
        }
        return;
    }
    if ([_artworkKey isEqualToString:b64]) return;
    _artworkKey = [b64 copy];

    NSArray<UIColor *> *cachedPalette = [_paletteCache objectForKey:b64];
    BOOL darkMode = BTIsDarkTrait(self);
    __weak typeof(self) weakSelf = self;
    NSString *token = _artworkKey;
    dispatch_async(_artQueue, ^{
        NSData *data = [[NSData alloc] initWithBase64EncodedString:token options:NSDataBase64DecodingIgnoreUnknownCharacters];
        UIImage *img = data.length ? [UIImage imageWithData:data] : nil;
        NSArray<UIColor *> *palette = cachedPalette ?: (img ? BTExtractThreeColorPalette(img, darkMode) : nil);
        dispatch_async(dispatch_get_main_queue(), ^{
            BTNowPlayingView *strong = weakSelf;
            if (!strong || ![strong->_artworkKey isEqualToString:token]) return;
            if (!img) {
                /* Graceful artwork decode failure: keep existing ambient palette instead of flashing black. */
                return;
            }
            if (palette) [strong->_paletteCache setObject:palette forKey:token];
            strong->_placeholderGlyph.hidden = YES;
            if (UIAccessibilityIsReduceMotionEnabled() || !strong->_artworkView.window) {
                strong->_artworkView.image = img;
            } else {
                [UIView transitionWithView:strong->_artworkView
                                  duration:0.24
                                   options:UIViewAnimationOptionTransitionCrossDissolve | UIViewAnimationOptionAllowUserInteraction
                                animations:^{ strong->_artworkView.image = img; }
                                completion:nil];
            }
            if (palette) [strong applyAmbientColors:palette];
        });
    });
}

- (void)clearArtworkCache {
    _artworkKey = nil;
    _artworkView.image = nil;
    _placeholderGlyph.hidden = NO;
    [_paletteCache removeAllObjects];
    [self applyAmbientColors:BTDefaultAmbientColors(BTIsDarkTrait(self))];
}

- (void)traitCollectionDidChange:(UITraitCollection *)previousTraitCollection {
    [super traitCollectionDidChange:previousTraitCollection];
    _videoSlotView.layer.borderColor = [BTTheme hairlineColor].CGColor;
    [_seekSlider setThumbImage:[self smallThumbImage] forState:UIControlStateNormal];
    [_paletteCache removeAllObjects];
    if (!_artworkView.image) {
        [self applyAmbientColors:BTDefaultAmbientColors(BTIsDarkTrait(self))];
    }
    [self refreshStatusStrip];
}

- (NSString *)cleanSourceName:(NSString *)raw {
    if (!raw.length) return @"";
    NSString *first = [raw componentsSeparatedByString:@"!"].firstObject ?: raw;
    if ([first.lowercaseString hasSuffix:@".exe"]) {
        first = [first substringToIndex:first.length - 4];
    }
    if ([first rangeOfString:@"Spotify" options:NSCaseInsensitiveSearch].location != NSNotFound) return @"Spotify";
    if ([first rangeOfString:@"Chrome" options:NSCaseInsensitiveSearch].location != NSNotFound) return @"Chrome";
    if ([first rangeOfString:@"Edge" options:NSCaseInsensitiveSearch].location != NSNotFound) return @"Edge";
    if ([first rangeOfString:@"Firefox" options:NSCaseInsensitiveSearch].location != NSNotFound) return @"Firefox";
    return first;
}

#pragma mark - Actions

- (void)playTapped { if (self.onPlayPauseTapped) self.onPlayPauseTapped(); }
- (void)prevTapped { if (self.onPreviousTapped) self.onPreviousTapped(); }
- (void)nextTapped { if (self.onNextTapped) self.onNextTapped(); }
- (void)commitSeek { if (self.onSeekCommitted) self.onSeekCommitted(_seekSlider.value); }
- (void)openVideoFocus { if (self.onOpenVideoFocusTapped) self.onOpenVideoFocusTapped(); }
- (void)returnToWindows { if (self.onReturnToWindowsTapped) self.onReturnToWindowsTapped(); }
- (void)openSettingsTapped { if (self.onOpenSettingsTapped) self.onOpenSettingsTapped(); }

@end
