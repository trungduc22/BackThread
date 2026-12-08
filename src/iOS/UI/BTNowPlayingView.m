#import "BTNowPlayingView.h"
#import "BTTheme.h"
#import <AVFoundation/AVFoundation.h>
#import <AVKit/AVKit.h>
#import <MediaPlayer/MediaPlayer.h>
#import <ImageIO/ImageIO.h>
#import <QuartzCore/QuartzCore.h>

static BOOL BTIsDarkTrait(UIView * _Nullable view) {
    (void)view;
    /* Now Playing stage always uses a rich dark obsidian backdrop so the 3 corner colors stay crisp and separated */
    return YES;
}

static NSArray<UIColor *> *BTDefaultAmbientColors(BOOL darkMode) {
    (void)darkMode;
    return @[
        [UIColor colorWithRed:0.18 green:0.34 blue:0.62 alpha:1.0],
        [UIColor colorWithRed:0.14 green:0.46 blue:0.48 alpha:1.0],
        [UIColor colorWithRed:0.34 green:0.22 blue:0.56 alpha:1.0]
    ];
}

static UIColor *BTTuneCornerGlowColor(CGFloat h, CGFloat s, CGFloat v, BOOL darkMode) {
    (void)darkMode;
    CGFloat wrappedH = fmod(h, 1.0);
    if (wrappedH < 0.0) wrappedH += 1.0;
    CGFloat outS = fmax(0.28, fmin(0.68, s * 0.95 + 0.06));
    CGFloat outV = fmax(0.36, fmin(0.66, v * 0.72 + 0.16));
    return [UIColor colorWithHue:wrappedH saturation:outS brightness:outV alpha:1.0];
}

static NSArray<UIColor *> *BTExtractThreeColorPalette(UIImage *image, BOOL darkMode) {
    if (!image || !image.CGImage) return BTDefaultAmbientColors(darkMode);
    enum { BTAmbientDim = 32, BTBuckets = 24 };
    const size_t dim = BTAmbientDim;
    uint8_t pixels[BTAmbientDim * BTAmbientDim * 4];
    memset(pixels, 0, sizeof(pixels));
    CGColorSpaceRef cs = CGColorSpaceCreateDeviceRGB();
    CGContextRef ctx = CGBitmapContextCreate(pixels, dim, dim, 8, dim * 4, cs, kCGImageAlphaPremultipliedLast | kCGBitmapByteOrder32Big);
    CGColorSpaceRelease(cs);
    if (!ctx) return BTDefaultAmbientColors(darkMode);
    CGContextDrawImage(ctx, CGRectMake(0, 0, dim, dim), image.CGImage);
    CGContextRelease(ctx);

    double wSum[BTBuckets] = {0}, rSum[BTBuckets] = {0}, gSum[BTBuckets] = {0}, bSum[BTBuckets] = {0};
    double totalWeight = 0.0;
    double fallbackR = 0, fallbackG = 0, fallbackB = 0, fallbackCount = 0;

    /* Crop top/bottom 14% and outer 6% margins to ignore YouTube 4:3 letterbox bars & corner badges */
    const size_t yStart = 4, yEnd = dim - 4;
    const size_t xStart = 2, xEnd = dim - 2;
    for (size_t y = yStart; y < yEnd; y++) {
        for (size_t x = xStart; x < xEnd; x++) {
            size_t idx = (y * dim + x) * 4;
            uint8_t alphaByte = pixels[idx + 3];
            if (alphaByte < 64) continue;
            double invAlpha = 255.0 / (double)alphaByte;
            CGFloat r = fmin(1.0, (pixels[idx] / 255.0) * invAlpha);
            CGFloat g = fmin(1.0, (pixels[idx + 1] / 255.0) * invAlpha);
            CGFloat b = fmin(1.0, (pixels[idx + 2] / 255.0) * invAlpha);
            fallbackR += r;
            fallbackG += g;
            fallbackB += b;
            fallbackCount += 1.0;

            CGFloat h = 0, s = 0, v = 0, a = 1;
            UIColor *c = [UIColor colorWithRed:r green:g blue:b alpha:1.0];
            if (![c getHue:&h saturation:&s brightness:&v alpha:&a]) continue;
            if (s < 0.14 || v < 0.12) continue;
            if (s < 0.20 && v > 0.90) continue;

            double weight = (0.35 + 0.65 * s) * (0.25 + 0.75 * v);
            int bucket = ((int)floor(h * BTBuckets)) % BTBuckets;
            if (bucket < 0) bucket += BTBuckets;
            wSum[bucket] += weight;
            rSum[bucket] += r * weight;
            gSum[bucket] += g * weight;
            bSum[bucket] += b * weight;
            totalWeight += weight;
        }
    }

    if (totalWeight <= 0.01 || fallbackCount < 1.0) {
        if (fallbackCount >= 1.0) {
            CGFloat h = 0, s = 0, v = 0, a = 1;
            UIColor *avg = [UIColor colorWithRed:fallbackR / fallbackCount green:fallbackG / fallbackCount blue:fallbackB / fallbackCount alpha:1.0];
            if ([avg getHue:&h saturation:&s brightness:&v alpha:&a]) {
                return @[
                    BTTuneCornerGlowColor(h, MAX(0.28, s), MAX(0.36, v), darkMode),
                    BTTuneCornerGlowColor(h + 0.055, MAX(0.25, s * 0.85), MAX(0.32, v * 0.92), darkMode),
                    BTTuneCornerGlowColor(h - 0.055, MAX(0.25, s * 0.85), MAX(0.38, v * 1.06), darkMode)
                ];
            }
        }
        return BTDefaultAmbientColors(darkMode);
    }

    /* Circular 3-tap smoothing so split hue boundaries merge into accurate dominant peaks */
    double smoothW[BTBuckets] = {0};
    for (int k = 0; k < BTBuckets; k++) {
        int prev = (k + BTBuckets - 1) % BTBuckets;
        int next = (k + 1) % BTBuckets;
        smoothW[k] = 0.25 * wSum[prev] + 0.50 * wSum[k] + 0.25 * wSum[next];
    }

    int picked[3] = {-1, -1, -1};
    const double minFraction[3] = { 0.0, 0.08, 0.06 };
    for (int slot = 0; slot < 3; slot++) {
        double bestW = 0.0;
        int bestIdx = -1;
        for (int k = 0; k < BTBuckets; k++) {
            BOOL tooClose = NO;
            for (int prev = 0; prev < slot; prev++) {
                if (picked[prev] < 0) continue;
                int diff = abs(k - picked[prev]);
                if (MIN(diff, BTBuckets - diff) < 2) {
                    tooClose = YES;
                    break;
                }
            }
            if (tooClose) continue;
            if (smoothW[k] > bestW) {
                bestW = smoothW[k];
                bestIdx = k;
            }
        }
        if (bestIdx >= 0 && bestW >= totalWeight * minFraction[slot] && wSum[bestIdx] > 0.001) {
            picked[slot] = bestIdx;
        }
    }

    if (picked[0] < 0) {
        CGFloat h = 0, s = 0, v = 0, a = 1;
        UIColor *avg = [UIColor colorWithRed:fallbackR / fallbackCount green:fallbackG / fallbackCount blue:fallbackB / fallbackCount alpha:1.0];
        if (![avg getHue:&h saturation:&s brightness:&v alpha:&a]) return BTDefaultAmbientColors(darkMode);
        return @[
            BTTuneCornerGlowColor(h, s, v, darkMode),
            BTTuneCornerGlowColor(h + 0.055, MAX(0.25, s * 0.85), v * 0.92, darkMode),
            BTTuneCornerGlowColor(h - 0.055, MAX(0.25, s * 0.85), v * 1.06, darkMode)
        ];
    }

    CGFloat hues[3] = {0}, sats[3] = {0}, vals[3] = {0};
    for (int slot = 0; slot < 3; slot++) {
        int b = picked[slot];
        if (b >= 0) {
            int prev = (b + BTBuckets - 1) % BTBuckets;
            int next = (b + 1) % BTBuckets;
            double rw = rSum[prev] * 0.5 + rSum[b] + rSum[next] * 0.5;
            double gw = gSum[prev] * 0.5 + gSum[b] + gSum[next] * 0.5;
            double bw = bSum[prev] * 0.5 + bSum[b] + bSum[next] * 0.5;
            double w = wSum[prev] * 0.5 + wSum[b] + wSum[next] * 0.5;
            UIColor *raw = [UIColor colorWithRed:rw / w green:gw / w blue:bw / w alpha:1.0];
            CGFloat a = 1.0;
            [raw getHue:&hues[slot] saturation:&sats[slot] brightness:&vals[slot] alpha:&a];
        } else {
            /* Mono or dual-tone artwork: derive gentle analogous shades (+-20 deg) instead of fake clashing hues */
            CGFloat shift = (slot == 1) ? 0.055 : -0.055;
            hues[slot] = hues[0] + shift;
            sats[slot] = fmax(0.25, sats[0] * 0.85);
            vals[slot] = (slot == 1) ? (vals[0] * 0.92) : fmin(1.0, vals[0] * 1.06);
        }
    }

    return @[
        BTTuneCornerGlowColor(hues[0], sats[0], vals[0], darkMode),
        BTTuneCornerGlowColor(hues[1], sats[1], vals[1], darkMode),
        BTTuneCornerGlowColor(hues[2], sats[2], vals[2], darkMode)
    ];
}

static UIImage *BTSpeakerGlyphImage(BOOL maxSpeaker, CGSize size) {
    UIGraphicsImageRendererFormat *fmt = [UIGraphicsImageRendererFormat defaultFormat];
    fmt.opaque = NO;
    UIGraphicsImageRenderer *r = [[UIGraphicsImageRenderer alloc] initWithSize:size format:fmt];
    UIImage *img = [r imageWithActions:^(UIGraphicsImageRendererContext *ctx) {
        CGContextRef c = ctx.CGContext;
        [[UIColor whiteColor] setFill];
        [[UIColor whiteColor] setStroke];
        CGFloat w = size.width, h = size.height;
        CGContextSetLineWidth(c, 1.45);
        CGContextSetLineCap(c, kCGLineCapRound);
        CGContextSetLineJoin(c, kCGLineJoinRound);

        /* Speaker cone */
        UIBezierPath *cone = [UIBezierPath bezierPath];
        [cone moveToPoint:CGPointMake(w * 0.12, h * 0.40)];
        [cone addLineToPoint:CGPointMake(w * 0.30, h * 0.40)];
        [cone addLineToPoint:CGPointMake(w * 0.50, h * 0.22)];
        [cone addLineToPoint:CGPointMake(w * 0.50, h * 0.78)];
        [cone addLineToPoint:CGPointMake(w * 0.30, h * 0.60)];
        [cone addLineToPoint:CGPointMake(w * 0.12, h * 0.60)];
        [cone closePath];
        [cone fill];

        /* Inner wave for max speaker icon */
        if (maxSpeaker) {
            CGPoint center = CGPointMake(w * 0.50, h * 0.50);
            UIBezierPath *w1 = [UIBezierPath bezierPathWithArcCenter:center radius:w * 0.20 startAngle:-0.65 endAngle:0.65 clockwise:YES];
            w1.lineWidth = 1.45;
            w1.lineCapStyle = kCGLineCapRound;
            [w1 stroke];

            UIBezierPath *w2 = [UIBezierPath bezierPathWithArcCenter:center radius:w * 0.34 startAngle:-0.72 endAngle:0.72 clockwise:YES];
            w2.lineWidth = 1.45;
            w2.lineCapStyle = kCGLineCapRound;
            [w2 stroke];
        }
    }];
    return [img imageWithRenderingMode:UIImageRenderingModeAlwaysTemplate];
}

static UIImage *BTWifiSignalGlyphImage(BOOL active) {
    CGSize sz = CGSizeMake(16.0, 13.0);
    UIGraphicsImageRendererFormat *fmt = [UIGraphicsImageRendererFormat defaultFormat];
    fmt.opaque = NO;
    UIGraphicsImageRenderer *r = [[UIGraphicsImageRenderer alloc] initWithSize:sz format:fmt];
    return [r imageWithActions:^(UIGraphicsImageRendererContext *ctx) {
        (void)ctx;
        UIColor *tint = [UIColor colorWithWhite:1.0 alpha:(active ? 0.92 : 0.28)];
        [tint setStroke];
        [tint setFill];
        CGPoint origin = CGPointMake(8.0, 10.6);
        CGFloat radii[3] = { 3.3, 5.9, 8.5 };
        for (int i = 0; i < 3; i++) {
            UIBezierPath *arc = [UIBezierPath bezierPathWithArcCenter:origin
                                                              radius:radii[i]
                                                          startAngle:(CGFloat)(-3.0 * M_PI / 4.0)
                                                            endAngle:(CGFloat)(-M_PI / 4.0)
                                                           clockwise:YES];
            arc.lineWidth = 1.45;
            arc.lineCapStyle = kCGLineCapRound;
            [arc stroke];
        }
        [[UIBezierPath bezierPathWithOvalInRect:CGRectMake(6.8, 9.4, 2.4, 2.4)] fill];
    }];
}

static UIImage *BTBluetoothGlyphImage(BOOL connected) {
    CGSize sz = CGSizeMake(11.0, 15.0);
    UIGraphicsImageRendererFormat *fmt = [UIGraphicsImageRendererFormat defaultFormat];
    fmt.opaque = NO;
    UIGraphicsImageRenderer *r = [[UIGraphicsImageRenderer alloc] initWithSize:sz format:fmt];
    return [r imageWithActions:^(UIGraphicsImageRendererContext *ctx) {
        (void)ctx;
        UIColor *tint = connected
            ? [UIColor colorWithRed:0.36 green:0.78 blue:1.0 alpha:1.0]
            : [UIColor colorWithWhite:1.0 alpha:0.28];
        [tint setStroke];
        UIBezierPath *rune = [UIBezierPath bezierPath];
        [rune moveToPoint:CGPointMake(2.2, 4.4)];
        [rune addLineToPoint:CGPointMake(8.4, 10.6)];
        [rune addLineToPoint:CGPointMake(5.4, 13.6)];
        [rune addLineToPoint:CGPointMake(5.4, 1.4)];
        [rune addLineToPoint:CGPointMake(8.4, 4.4)];
        [rune addLineToPoint:CGPointMake(2.2, 10.6)];
        rune.lineWidth = 1.35;
        rune.lineCapStyle = kCGLineCapRound;
        rune.lineJoinStyle = kCGLineJoinRound;
        [rune stroke];
    }];
}

static UIImage *BTBatteryGlyphImage(float level, BOOL charging) {
    CGSize sz = CGSizeMake(33.0, 14.0);
    UIGraphicsImageRendererFormat *fmt = [UIGraphicsImageRendererFormat defaultFormat];
    fmt.opaque = NO;
    UIGraphicsImageRenderer *renderer = [[UIGraphicsImageRenderer alloc] initWithSize:sz format:fmt];
    return [renderer imageWithActions:^(UIGraphicsImageRendererContext *ctx) {
        CGContextRef c = ctx.CGContext;
        CGRect body = CGRectMake(1.0, 1.0, 28.0, 12.0);
        UIBezierPath *outline = [UIBezierPath bezierPathWithRoundedRect:body cornerRadius:3.5];
        [[UIColor colorWithWhite:1.0 alpha:0.52] setStroke];
        outline.lineWidth = 1.05;
        [outline stroke];

        /* Terminal nub */
        UIBezierPath *nub = [UIBezierPath bezierPathWithRoundedRect:CGRectMake(30.0, 4.8, 2.0, 4.4) cornerRadius:1.0];
        [[UIColor colorWithWhite:1.0 alpha:0.52] setFill];
        [nub fill];

        /* Charge fill inside capsule */
        float clamped = (level < 0.0f) ? 0.5f : fmaxf(0.05f, fminf(1.0f, level));
        CGRect inner = CGRectInset(body, 1.5, 1.5);
        CGFloat fillW = MAX(2.0, inner.size.width * clamped);
        CGRect fillRect = CGRectMake(inner.origin.x, inner.origin.y, fillW, inner.size.height);
        BOOL low = (!charging && clamped <= 0.20f);
        UIColor *fillColor = charging
            ? [BTTheme accentGreen]
            : (low ? [UIColor colorWithRed:1.0 green:0.27 blue:0.23 alpha:0.95] : [UIColor colorWithWhite:1.0 alpha:0.90]);
        [fillColor setFill];
        [[UIBezierPath bezierPathWithRoundedRect:fillRect cornerRadius:2.0] fill];

        /* Percentage number rendered directly inside battery capsule (iOS 16/17/18 style) */
        int pct = (level >= 0.0f) ? (int)lroundf(level * 100.0f) : 50;
        NSString *pctStr = [NSString stringWithFormat:@"%d", pct];
        UIFont *font = [UIFont monospacedDigitSystemFontOfSize:8.5 weight:UIFontWeightBold];
        NSMutableParagraphStyle *ps = [NSMutableParagraphStyle new];
        ps.alignment = NSTextAlignmentCenter;

        CGRect textBox = charging
            ? CGRectMake(inner.origin.x, inner.origin.y - 0.5, inner.size.width - 5.5, inner.size.height + 1.0)
            : CGRectMake(inner.origin.x, inner.origin.y - 0.5, inner.size.width, inner.size.height + 1.0);
        CGSize textSz = [pctStr sizeWithAttributes:@{NSFontAttributeName: font}];
        CGRect drawRect = CGRectMake(textBox.origin.x,
                                     inner.origin.y + floor((inner.size.height - textSz.height) * 0.5),
                                     textBox.size.width,
                                     textSz.height);

        UIColor *onFillTextColor = (charging || low)
            ? [UIColor whiteColor]
            : [UIColor colorWithWhite:0.06 alpha:0.94];
        UIColor *offFillTextColor = [UIColor colorWithWhite:1.0 alpha:0.92];

        CGContextSaveGState(c);
        CGContextClipToRect(c, fillRect);
        [pctStr drawInRect:drawRect withAttributes:@{
            NSFontAttributeName: font,
            NSForegroundColorAttributeName: onFillTextColor,
            NSParagraphStyleAttributeName: ps
        }];
        CGContextRestoreGState(c);

        if (fillW < inner.size.width - 0.5) {
            CGRect unfilledRect = CGRectMake(CGRectGetMaxX(fillRect), inner.origin.y, inner.size.width - fillW, inner.size.height);
            CGContextSaveGState(c);
            CGContextClipToRect(c, unfilledRect);
            [pctStr drawInRect:drawRect withAttributes:@{
                NSFontAttributeName: font,
                NSForegroundColorAttributeName: offFillTextColor,
                NSParagraphStyleAttributeName: ps
            }];
            CGContextRestoreGState(c);
        }

        if (charging) {
            UIBezierPath *bolt = [UIBezierPath bezierPath];
            CGFloat bx = CGRectGetMaxX(inner) - 5.4;
            CGFloat by = inner.origin.y + 1.1;
            [bolt moveToPoint:CGPointMake(bx + 3.2, by)];
            [bolt addLineToPoint:CGPointMake(bx + 0.2, by + 3.8)];
            [bolt addLineToPoint:CGPointMake(bx + 2.2, by + 3.8)];
            [bolt addLineToPoint:CGPointMake(bx + 1.2, by + 7.2)];
            [bolt addLineToPoint:CGPointMake(bx + 4.4, by + 3.2)];
            [bolt addLineToPoint:CGPointMake(bx + 2.3, by + 3.2)];
            [bolt closePath];
            [[UIColor whiteColor] setFill];
            [bolt fill];
        }
    }];
}

static NSString *BTNowStr(id val, NSString *fallback) {
    return [val isKindOfClass:NSString.class] ? val : fallback;
}

static double BTNowNum(id val) {
    return [val isKindOfClass:NSNumber.class] ? [val doubleValue] : 0.0;
}

@implementation BTNowPlayingView {
    CALayer *_ambientBaseLayer;
    CALayer *_ambientSwirlLayer;
    CALayer *_ambientDriftLayer;
    CAGradientLayer *_cornerGlowPrimary;
    CAGradientLayer *_cornerGlowSecondary;
    CAGradientLayer *_cornerGlowAccent;
    CGFloat _ambientSwirlAngle;
    UIView *_dimVeil;
    NSCache<NSString *, NSArray<UIColor *> *> *_paletteCache;

    UIView *_statusStrip;
    UILabel *_clockLabel;
    UILabel *_notifBadgeLabel;
    UIImageView *_btIndicatorView;
    UIImageView *_wifiIndicatorView;
    UIImageView *_batteryIconView;
    NSUInteger _notificationCount;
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
    MPVolumeView *_hudSuppressVolumeView;
    UIImageView *_volMinIcon;
    UISlider *_volumeSlider;
    UIImageView *_volMaxIcon;
    AVRoutePickerView *_routePicker;
    UIButton *_videoFocusButton;
    UIButton *_returnButton;
    UIButton *_offloadButton;
    BOOL _offloadPending;
    NSString *_offloadErrorText;
    NSTimer *_offloadTimeoutTimer;
    NSTimeInterval _lastVolumeDispatchTime;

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

        /* Three-color living swirling radial orbs driven by artwork palette */
        _ambientBaseLayer = [CALayer layer];
        _ambientBaseLayer.backgroundColor = [self baseAmbientCGColorForDark:BTIsDarkTrait(self)];
        [self.layer insertSublayer:_ambientBaseLayer atIndex:0];

        _ambientSwirlLayer = [CALayer layer];
        _ambientDriftLayer = [CALayer layer];
        [_ambientSwirlLayer addSublayer:_ambientDriftLayer];
        [self.layer insertSublayer:_ambientSwirlLayer above:_ambientBaseLayer];

        _cornerGlowPrimary = [self makeCornerGlowLayerWithStart:CGPointMake(0.5, 0.5) end:CGPointMake(1.0, 1.0) locations:@[@0.0, @0.46, @1.0]];
        _cornerGlowSecondary = [self makeCornerGlowLayerWithStart:CGPointMake(0.5, 0.5) end:CGPointMake(1.0, 1.0) locations:@[@0.0, @0.46, @1.0]];
        _cornerGlowAccent = [self makeCornerGlowLayerWithStart:CGPointMake(0.5, 0.5) end:CGPointMake(1.0, 1.0) locations:@[@0.0, @0.46, @1.0]];
        [_ambientDriftLayer addSublayer:_cornerGlowPrimary];
        [_ambientDriftLayer addSublayer:_cornerGlowSecondary];
        [_ambientDriftLayer addSublayer:_cornerGlowAccent];

        NSArray<UIColor *> *defaults = BTDefaultAmbientColors(BTIsDarkTrait(self));
        _currentAmbientColors = nil;
        [self applyAmbientColors:defaults animated:NO];
        [self startAmbientDriftIfNeeded];

        /* Subtle veil for 4.5s idle dimming (preserves faint 3-color ambient; never touches system brightness) */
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
        _clockLabel.font = [UIFont monospacedDigitSystemFontOfSize:16.0 weight:UIFontWeightSemibold];
        _clockLabel.textColor = [UIColor whiteColor];
        [_statusStrip addSubview:_clockLabel];

        _notifBadgeLabel = [UILabel new];
        _notifBadgeLabel.font = [UIFont monospacedDigitSystemFontOfSize:10.0 weight:UIFontWeightBold];
        _notifBadgeLabel.textAlignment = NSTextAlignmentCenter;
        _notifBadgeLabel.textColor = [UIColor colorWithWhite:1.0 alpha:0.65];
        _notifBadgeLabel.backgroundColor = [UIColor colorWithWhite:1.0 alpha:0.18];
        _notifBadgeLabel.layer.cornerRadius = 8.5;
        _notifBadgeLabel.clipsToBounds = YES;
        _notifBadgeLabel.text = @"0";
        [_statusStrip addSubview:_notifBadgeLabel];

        _btIndicatorView = [UIImageView new];
        _btIndicatorView.contentMode = UIViewContentModeScaleAspectFit;
        [_statusStrip addSubview:_btIndicatorView];

        _wifiIndicatorView = [UIImageView new];
        _wifiIndicatorView.contentMode = UIViewContentModeScaleAspectFit;
        [_statusStrip addSubview:_wifiIndicatorView];

        _batteryIconView = [UIImageView new];
        _batteryIconView.contentMode = UIViewContentModeScaleAspectFit;
        [_statusStrip addSubview:_batteryIconView];

        UIDevice.currentDevice.batteryMonitoringEnabled = YES;

        /* Album artwork / compact video container */
        _artShadowContainer = [UIView new];
        _artShadowContainer.backgroundColor = [UIColor clearColor];
        _artShadowContainer.layer.shadowColor = [UIColor blackColor].CGColor;
        _artShadowContainer.layer.shadowOpacity = 0.36f;
        _artShadowContainer.layer.shadowRadius = 18.0;
        _artShadowContainer.layer.shadowOffset = CGSizeMake(0.0, 10.0);
        [self addSubview:_artShadowContainer];

        _videoSlotView = [UIView new];
        _videoSlotView.backgroundColor = [UIColor colorWithWhite:1.0 alpha:0.08];
        _videoSlotView.layer.cornerRadius = 12.0;
        _videoSlotView.layer.borderWidth = 1.0 / UIScreen.mainScreen.scale;
        _videoSlotView.layer.borderColor = [UIColor colorWithWhite:1.0 alpha:0.14].CGColor;
        _videoSlotView.clipsToBounds = YES;
        [_artShadowContainer addSubview:_videoSlotView];

        _artworkView = [UIImageView new];
        _artworkView.backgroundColor = [UIColor clearColor];
        _artworkView.contentMode = UIViewContentModeScaleAspectFill;
        _artworkView.clipsToBounds = YES;
        _artworkView.userInteractionEnabled = YES;
        [_videoSlotView addSubview:_artworkView];

        _placeholderGlyph = [[UIImageView alloc] initWithImage:[BTTheme glyphNamed:@"music" size:44.0]];
        _placeholderGlyph.tintColor = [UIColor colorWithWhite:1.0 alpha:0.45];
        _placeholderGlyph.contentMode = UIViewContentModeCenter;
        [_videoSlotView addSubview:_placeholderGlyph];

        /* Typography: crisp light-on-dark Apple Music-grade hierarchy */
        _titleLabel = [UILabel new];
        _titleLabel.font = [BTTheme dynamicFontForTextStyle:UIFontTextStyleTitle2 weight:UIFontWeightBold maxPointSize:25.0];
        _titleLabel.textColor = [UIColor whiteColor];
        _titleLabel.numberOfLines = 2;
        _titleLabel.lineBreakMode = NSLineBreakByTruncatingTail;
        _titleLabel.text = @"Not Connected";
        [self addSubview:_titleLabel];

        _artistLabel = [UILabel new];
        _artistLabel.font = [BTTheme dynamicFontForTextStyle:UIFontTextStyleBody weight:UIFontWeightRegular maxPointSize:17.0];
        _artistLabel.textColor = [UIColor colorWithWhite:1.0 alpha:0.78];
        _artistLabel.numberOfLines = 2;
        _artistLabel.lineBreakMode = NSLineBreakByTruncatingTail;
        _artistLabel.text = @"Connect over USB or pair over Wi-Fi in Settings.";
        [self addSubview:_artistLabel];

        _statusLabel = [UILabel new];
        _statusLabel.font = [BTTheme dynamicFontForTextStyle:UIFontTextStyleFootnote weight:UIFontWeightMedium maxPointSize:14.0];
        _statusLabel.textColor = [UIColor colorWithWhite:1.0 alpha:0.60];
        _statusLabel.numberOfLines = 1;
        _statusLabel.lineBreakMode = NSLineBreakByTruncatingTail;
        _statusLabel.text = @"";
        [self addSubview:_statusLabel];

        if (@available(iOS 13.0, *)) {
            _bufferingSpinner = [[UIActivityIndicatorView alloc] initWithActivityIndicatorStyle:UIActivityIndicatorViewStyleMedium];
            _bufferingSpinner.color = [UIColor whiteColor];
        } else {
#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Wdeprecated-declarations"
            _bufferingSpinner = [[UIActivityIndicatorView alloc] initWithActivityIndicatorStyle:UIActivityIndicatorViewStyleWhite];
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
        _seekSlider.minimumTrackTintColor = [UIColor whiteColor];
        _seekSlider.maximumTrackTintColor = [UIColor colorWithWhite:1.0 alpha:0.24];
        [_seekSlider setThumbImage:[self smallThumbImage] forState:UIControlStateNormal];
        [_seekSlider addTarget:self action:@selector(commitSeek)
              forControlEvents:UIControlEventTouchUpInside | UIControlEventTouchUpOutside | UIControlEventTouchCancel];
        [_controlsContainer addSubview:_seekSlider];

        _elapsedLabel = [UILabel new];
        _elapsedLabel.font = [UIFont monospacedDigitSystemFontOfSize:11.0 weight:UIFontWeightMedium];
        _elapsedLabel.textColor = [UIColor colorWithWhite:1.0 alpha:0.72];
        _elapsedLabel.text = @"0:00";
        [_controlsContainer addSubview:_elapsedLabel];

        _durationLabel = [UILabel new];
        _durationLabel.font = [UIFont monospacedDigitSystemFontOfSize:11.0 weight:UIFontWeightMedium];
        _durationLabel.textColor = [UIColor colorWithWhite:1.0 alpha:0.72];
        _durationLabel.textAlignment = NSTextAlignmentRight;
        _durationLabel.text = @"0:00";
        [_controlsContainer addSubview:_durationLabel];

        _prevButton = [UIButton buttonWithType:UIButtonTypeSystem];
        [_prevButton setImage:[BTTheme glyphNamed:@"previous" size:24.0] forState:UIControlStateNormal];
        _prevButton.tintColor = [UIColor whiteColor];
        _prevButton.accessibilityLabel = @"Previous track";
        [_prevButton addTarget:self action:@selector(prevTapped) forControlEvents:UIControlEventTouchUpInside];
        [_controlsContainer addSubview:_prevButton];

        _playButton = [UIButton buttonWithType:UIButtonTypeSystem];
        [_playButton setImage:[BTTheme glyphNamed:@"play" size:28.0] forState:UIControlStateNormal];
        _playButton.tintColor = [UIColor whiteColor];
        _playButton.backgroundColor = [UIColor colorWithWhite:1.0 alpha:0.16];
        _playButton.layer.cornerRadius = 28.0;
        _playButton.accessibilityLabel = @"Play";
        [_playButton addTarget:self action:@selector(playTapped) forControlEvents:UIControlEventTouchUpInside];
        [_controlsContainer addSubview:_playButton];

        _nextButton = [UIButton buttonWithType:UIButtonTypeSystem];
        [_nextButton setImage:[BTTheme glyphNamed:@"next" size:24.0] forState:UIControlStateNormal];
        _nextButton.tintColor = [UIColor whiteColor];
        _nextButton.accessibilityLabel = @"Next track";
        [_nextButton addTarget:self action:@selector(nextTapped) forControlEvents:UIControlEventTouchUpInside];
        [_controlsContainer addSubview:_nextButton];
        _prevButton.enabled = _playButton.enabled = _nextButton.enabled = NO;

        /* Offscreen MPVolumeView suppresses iOS system volume HUD popup while keeping control clean */
        _hudSuppressVolumeView = [[MPVolumeView alloc] initWithFrame:CGRectMake(-2000.0, -2000.0, 1.0, 1.0)];
        _hudSuppressVolumeView.alpha = 0.01;
        _hudSuppressVolumeView.userInteractionEnabled = NO;
#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Wdeprecated-declarations"
        _hudSuppressVolumeView.showsVolumeSlider = YES;
        _hudSuppressVolumeView.showsRouteButton = NO;
#pragma clang diagnostic pop
        [self addSubview:_hudSuppressVolumeView];

        /* Bottom audio app-gain slider + AirPlay Route Picker + contextual PiP buttons */
        _bottomStrip = [UIView new];
        [self addSubview:_bottomStrip];

        _volMinIcon = [[UIImageView alloc] initWithImage:BTSpeakerGlyphImage(NO, CGSizeMake(16.0, 16.0))];
        _volMinIcon.tintColor = [UIColor colorWithWhite:1.0 alpha:0.75];
        _volMinIcon.contentMode = UIViewContentModeCenter;
        [_bottomStrip addSubview:_volMinIcon];

        _volumeSlider = [UISlider new];
        _volumeSlider.minimumValue = 0.0f;
        _volumeSlider.maximumValue = 1.0f;
        _volumeSlider.value = 1.0f;
        _volumeSlider.minimumTrackTintColor = [UIColor whiteColor];
        _volumeSlider.maximumTrackTintColor = [UIColor colorWithWhite:1.0 alpha:0.24];
        [_volumeSlider setThumbImage:[self smallThumbImage] forState:UIControlStateNormal];
        [_volumeSlider addTarget:self action:@selector(volumeSliderChanged) forControlEvents:UIControlEventValueChanged];
        [_volumeSlider addTarget:self action:@selector(volumeSliderTouchDown) forControlEvents:UIControlEventTouchDown];
        [_volumeSlider addTarget:self action:@selector(volumeSliderCommitted) forControlEvents:UIControlEventTouchUpInside | UIControlEventTouchUpOutside | UIControlEventTouchCancel];
        [_bottomStrip addSubview:_volumeSlider];

        _volMaxIcon = [[UIImageView alloc] initWithImage:BTSpeakerGlyphImage(YES, CGSizeMake(18.0, 18.0))];
        _volMaxIcon.tintColor = [UIColor colorWithWhite:1.0 alpha:0.75];
        _volMaxIcon.contentMode = UIViewContentModeCenter;
        [_bottomStrip addSubview:_volMaxIcon];

        _routePicker = [[AVRoutePickerView alloc] initWithFrame:CGRectZero];
        _routePicker.tintColor = [UIColor colorWithWhite:1.0 alpha:0.80];
        _routePicker.activeTintColor = [BTTheme systemTintColor];
        [_bottomStrip addSubview:_routePicker];

        _videoFocusButton = [BTTheme primaryButtonWithTitle:@"Xem video" target:self action:@selector(openVideoFocus)];
        _videoFocusButton.hidden = YES;
        [_bottomStrip addSubview:_videoFocusButton];

        _returnButton = [BTTheme pillButtonWithTitle:@"Về PC" target:self action:@selector(returnToWindows)];
        _returnButton.backgroundColor = [UIColor colorWithWhite:1.0 alpha:0.16];
        [_returnButton setTitleColor:[UIColor whiteColor] forState:UIControlStateNormal];
        _returnButton.hidden = YES;
        [_bottomStrip addSubview:_returnButton];

        _offloadButton = [BTTheme compactPillButtonWithTitle:@"Phát trên ĐT" target:self action:@selector(offloadToPhoneTapped)];
        _offloadButton.backgroundColor = [BTTheme systemTintColor];
        [_offloadButton setTitleColor:[UIColor whiteColor] forState:UIControlStateNormal];
        _offloadButton.hidden = YES;
        [_bottomStrip addSubview:_offloadButton];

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
    [_offloadTimeoutTimer invalidate];
    [_emptyMetadataGraceTimer invalidate];
}

- (UIView *)hitTest:(CGPoint)point withEvent:(UIEvent *)event {
    if (CGRectContainsPoint(self.bounds, point)) {
        [self resetIdleDimTimer];
    }
    return [super hitTest:point withEvent:event];
}

- (void)safeAreaInsetsDidChange {
    [super safeAreaInsetsDidChange];
    [self setNeedsLayout];
}

- (BOOL)shouldDimWhenIdle {
    BOOL landscape = self.bounds.size.width > self.bounds.size.height;
    return landscape || (!_isDisconnected && _isPlaying);
}

- (void)refreshIdleDimSchedule {
    if ([self shouldDimWhenIdle]) {
        if (!_isIdleDimmed && !_idleDimTimer) {
            __weak typeof(self) weakSelf = self;
            _idleDimTimer = [NSTimer scheduledTimerWithTimeInterval:4.5 repeats:NO block:^(NSTimer *timer) {
                (void)timer;
                [weakSelf applyIdleDimState:YES];
            }];
        }
    } else {
        [_idleDimTimer invalidate];
        _idleDimTimer = nil;
        if (_isIdleDimmed) {
            [self applyIdleDimState:NO];
        }
    }
}

- (void)resetIdleDimTimer {
    [_idleDimTimer invalidate];
    _idleDimTimer = nil;
    if (_isIdleDimmed) {
        [self applyIdleDimState:NO];
    }
    if (![self shouldDimWhenIdle]) {
        return;
    }
    __weak typeof(self) weakSelf = self;
    _idleDimTimer = [NSTimer scheduledTimerWithTimeInterval:4.5 repeats:NO block:^(NSTimer *timer) {
        (void)timer;
        [weakSelf applyIdleDimState:YES];
    }];
}

- (void)animateLayer:(CALayer *)layer toOpacity:(float)target duration:(NSTimeInterval)dur timing:(CAMediaTimingFunctionName)timing {
    float from = layer.presentationLayer ? ((CALayer *)layer.presentationLayer).opacity : layer.opacity;
    CABasicAnimation *anim = [CABasicAnimation animationWithKeyPath:@"opacity"];
    anim.fromValue = @(from);
    anim.toValue = @(target);
    anim.duration = dur;
    anim.timingFunction = [CAMediaTimingFunction functionWithName:timing];
    [CATransaction begin];
    [CATransaction setDisableActions:YES];
    layer.opacity = target;
    [CATransaction commit];
    [layer removeAnimationForKey:@"btIdleOpacity"];
    [layer addAnimation:anim forKey:@"btIdleOpacity"];
}

- (void)applyIdleDimState:(BOOL)dimmed {
    if (_isIdleDimmed == dimmed) return;
    _isIdleDimmed = dimmed;

    NSTimeInterval dur = dimmed ? 4.5 : 1.0;
    CAMediaTimingFunctionName timing = dimmed ? kCAMediaTimingFunctionEaseInEaseOut : kCAMediaTimingFunctionEaseOut;

    [self animateLayer:_dimVeil.layer toOpacity:(dimmed ? 0.48f : 0.0f) duration:dur timing:timing];
    [self animateLayer:_cornerGlowPrimary toOpacity:(dimmed ? 0.68f : 1.0f) duration:dur timing:timing];
    [self animateLayer:_cornerGlowSecondary toOpacity:(dimmed ? 0.68f : 1.0f) duration:dur timing:timing];
    [self animateLayer:_cornerGlowAccent toOpacity:(dimmed ? 0.68f : 1.0f) duration:dur timing:timing];
    /* Keep interactive buttons, sliders, and title crystal-clear even while stage dims */
    [self animateLayer:_controlsContainer.layer toOpacity:1.0f duration:dur timing:timing];
    [self animateLayer:_bottomStrip.layer toOpacity:1.0f duration:dur timing:timing];
    [self animateLayer:_titleLabel.layer toOpacity:1.0f duration:dur timing:timing];
    [self animateLayer:_artistLabel.layer toOpacity:(dimmed ? 0.88f : 1.0f) duration:dur timing:timing];
    [self animateLayer:_statusStrip.layer toOpacity:(dimmed ? 0.65f : 1.0f) duration:dur timing:timing];

    if (self.onIdleDimChanged) {
        self.onIdleDimChanged(dimmed, dur);
    }
}

- (CAGradientLayer *)makeCornerGlowLayerWithStart:(CGPoint)start end:(CGPoint)end locations:(NSArray<NSNumber *> *)locs {
    CAGradientLayer *layer = [CAGradientLayer layer];
    layer.type = kCAGradientLayerRadial;
    layer.startPoint = start;
    layer.endPoint = end;
    layer.locations = locs;
    return layer;
}

- (CGColorRef)baseAmbientCGColorForDark:(BOOL)darkMode {
    (void)darkMode;
    return [UIColor colorWithRed:0.045 green:0.055 blue:0.085 alpha:1.0].CGColor;
}

- (NSArray *)cornerColorsForColor:(UIColor *)color alphas:(const CGFloat[3])alphas {
    return @[
        (id)[color colorWithAlphaComponent:alphas[0]].CGColor,
        (id)[color colorWithAlphaComponent:alphas[1]].CGColor,
        (id)[color colorWithAlphaComponent:0.0].CGColor
    ];
}

- (void)animateGradientLayer:(CAGradientLayer *)layer toColors:(NSArray *)toColors duration:(NSTimeInterval)dur animated:(BOOL)animated {
    if (!animated) {
        [layer removeAnimationForKey:@"ambientColors"];
        [CATransaction begin];
        [CATransaction setDisableActions:YES];
        layer.colors = toColors;
        [CATransaction commit];
        return;
    }
    NSArray *fromColors = layer.presentationLayer ? ((CAGradientLayer *)layer.presentationLayer).colors : layer.colors;
    [layer removeAnimationForKey:@"ambientColors"];
    CABasicAnimation *anim = [CABasicAnimation animationWithKeyPath:@"colors"];
    anim.fromValue = fromColors ?: toColors;
    anim.toValue = toColors;
    anim.duration = dur;
    anim.timingFunction = [CAMediaTimingFunction functionWithName:kCAMediaTimingFunctionEaseInEaseOut];
    [CATransaction begin];
    [CATransaction setDisableActions:YES];
    layer.colors = toColors;
    [CATransaction commit];
    [layer addAnimation:anim forKey:@"ambientColors"];
}

- (void)refreshStatusStrip {
    static NSDateFormatter *fmt = nil;
    static dispatch_once_t onceToken;
    dispatch_once(&onceToken, ^{
        fmt = [NSDateFormatter new];
        fmt.dateFormat = @"HH:mm";
    });
    _clockLabel.text = [fmt stringFromDate:[NSDate date]];

    /* Bluetooth indicator: bright when an active Bluetooth audio route is connected, dim otherwise */
    BOOL hasBt = NO;
    for (AVAudioSessionPortDescription *outPort in AVAudioSession.sharedInstance.currentRoute.outputs) {
        if ([outPort.portType isEqualToString:AVAudioSessionPortBluetoothA2DP] ||
            [outPort.portType isEqualToString:AVAudioSessionPortBluetoothHFP] ||
            [outPort.portType isEqualToString:AVAudioSessionPortBluetoothLE]) {
            hasBt = YES;
            break;
        }
    }
    _btIndicatorView.image = BTBluetoothGlyphImage(hasBt);
    _wifiIndicatorView.image = BTWifiSignalGlyphImage(!_isDisconnected);

    if (_notificationCount > 0) {
        _notifBadgeLabel.text = (_notificationCount > 99) ? @"99+" : [NSString stringWithFormat:@"%lu", (unsigned long)_notificationCount];
        _notifBadgeLabel.backgroundColor = [UIColor colorWithRed:1.0 green:0.27 blue:0.23 alpha:0.95];
        _notifBadgeLabel.textColor = [UIColor whiteColor];
    } else {
        _notifBadgeLabel.text = @"0";
        _notifBadgeLabel.backgroundColor = [UIColor colorWithWhite:1.0 alpha:0.18];
        _notifBadgeLabel.textColor = [UIColor colorWithWhite:1.0 alpha:0.65];
    }

    float level = UIDevice.currentDevice.batteryLevel;
    UIDeviceBatteryState st = UIDevice.currentDevice.batteryState;
    BOOL charging = (st == UIDeviceBatteryStateCharging || st == UIDeviceBatteryStateFull);
    _batteryIconView.image = BTBatteryGlyphImage(level, charging);
    [self setNeedsLayout];
}

- (void)updateNotificationCount:(NSUInteger)count {
    if (_notificationCount == count) return;
    _notificationCount = count;
    [self refreshStatusStrip];
}

- (void)startAmbientDriftIfNeeded {
    if (UIAccessibilityIsReduceMotionEnabled()) {
        [_ambientDriftLayer removeAnimationForKey:@"ambientDriftRotation"];
        return;
    }
    if ([_ambientDriftLayer animationForKey:@"ambientDriftRotation"]) return;
    CABasicAnimation *drift = [CABasicAnimation animationWithKeyPath:@"transform.rotation.z"];
    drift.fromValue = @(0.0);
    drift.toValue = @(M_PI * 2.0);
    drift.duration = 42.0;
    drift.repeatCount = HUGE_VALF;
    drift.removedOnCompletion = NO;
    [_ambientDriftLayer addAnimation:drift forKey:@"ambientDriftRotation"];
}

- (void)applyAmbientColors:(NSArray<UIColor *> *)colors {
    [self applyAmbientColors:colors animated:YES];
}

- (void)applyAmbientColors:(NSArray<UIColor *> *)colors animated:(BOOL)animated {
    BOOL darkMode = BTIsDarkTrait(self);
    if (colors.count < 3) colors = BTDefaultAmbientColors(darkMode);
    if (_currentAmbientColors && [_currentAmbientColors isEqualToArray:colors]) return;
    _currentAmbientColors = [colors copy];

    CGFloat h0 = 0, s0 = 0, v0 = 0, a0 = 1.0;
    [colors[0] getHue:&h0 saturation:&s0 brightness:&v0 alpha:&a0];
    UIColor *baseTint = [UIColor colorWithHue:h0 saturation:fmin(0.40, s0 * 0.65) brightness:0.12 alpha:1.0];
    CGColorRef targetBaseCG = baseTint.CGColor;
    if (!animated) {
        [_ambientBaseLayer removeAnimationForKey:@"ambientBaseBg"];
        [CATransaction begin];
        [CATransaction setDisableActions:YES];
        _ambientBaseLayer.backgroundColor = targetBaseCG;
        [CATransaction commit];
    } else {
        CGColorRef fromBaseCG = _ambientBaseLayer.presentationLayer ? ((CALayer *)_ambientBaseLayer.presentationLayer).backgroundColor : _ambientBaseLayer.backgroundColor;
        [_ambientBaseLayer removeAnimationForKey:@"ambientBaseBg"];
        CABasicAnimation *baseAnim = [CABasicAnimation animationWithKeyPath:@"backgroundColor"];
        baseAnim.fromValue = (__bridge id)(fromBaseCG ?: targetBaseCG);
        baseAnim.toValue = (__bridge id)targetBaseCG;
        baseAnim.duration = 1.35;
        baseAnim.timingFunction = [CAMediaTimingFunction functionWithName:kCAMediaTimingFunctionEaseInEaseOut];
        [CATransaction begin];
        [CATransaction setDisableActions:YES];
        _ambientBaseLayer.backgroundColor = targetBaseCG;
        [CATransaction commit];
        [_ambientBaseLayer addAnimation:baseAnim forKey:@"ambientBaseBg"];
    }

    const CGFloat a1[3] = { 0.56, 0.24, 0.0 };
    const CGFloat a2[3] = { 0.48, 0.20, 0.0 };
    const CGFloat a3[3] = { 0.44, 0.18, 0.0 };

    [self animateGradientLayer:_cornerGlowPrimary toColors:[self cornerColorsForColor:colors[0] alphas:a1] duration:1.35 animated:animated];
    [self animateGradientLayer:_cornerGlowSecondary toColors:[self cornerColorsForColor:colors[1] alphas:a2] duration:1.35 animated:animated];
    [self animateGradientLayer:_cornerGlowAccent toColors:[self cornerColorsForColor:colors[2] alphas:a3] duration:1.35 animated:animated];

    if (animated && !UIAccessibilityIsReduceMotionEnabled()) {
        CALayer *pres = (CALayer *)_ambientSwirlLayer.presentationLayer;
        NSNumber *fromNum = pres ? [pres valueForKeyPath:@"transform.rotation.z"] : @(_ambientSwirlAngle);
        double fromAngle = fromNum ? fromNum.doubleValue : (double)_ambientSwirlAngle;
        _ambientSwirlAngle += 0.72;
        CABasicAnimation *swirl = [CABasicAnimation animationWithKeyPath:@"transform.rotation.z"];
        swirl.fromValue = @(fromAngle);
        swirl.toValue = @(_ambientSwirlAngle);
        swirl.duration = 1.65;
        swirl.timingFunction = [CAMediaTimingFunction functionWithControlPoints:0.22f :1.0f :0.36f :1.0f];
        [CATransaction begin];
        [CATransaction setDisableActions:YES];
        _ambientSwirlLayer.transform = CATransform3DMakeRotation(_ambientSwirlAngle, 0.0, 0.0, 1.0);
        [CATransaction commit];
        [_ambientSwirlLayer removeAnimationForKey:@"ambientSwirl"];
        [_ambientSwirlLayer addAnimation:swirl forKey:@"ambientSwirl"];
    }
    [self startAmbientDriftIfNeeded];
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
    UIColor *fill = [UIColor whiteColor];
    return [r imageWithActions:^(UIGraphicsImageRendererContext *ctx) {
        [fill setFill];
        CGContextFillEllipseInRect(ctx.CGContext, CGRectMake(1.0, 1.0, 10.0, 10.0));
    }];
}

- (void)layoutSubviews {
    [super layoutSubviews];

    CGFloat w = self.bounds.size.width;
    CGFloat h = self.bounds.size.height;
    CGFloat swirlSide = ceil(hypot(w, h) * 1.25);

    [CATransaction begin];
    [CATransaction setDisableActions:YES];
    _ambientBaseLayer.frame = self.bounds;
    _ambientSwirlLayer.bounds = CGRectMake(0.0, 0.0, swirlSide, swirlSide);
    _ambientSwirlLayer.position = CGPointMake(w * 0.5, h * 0.5);
    _ambientDriftLayer.bounds = CGRectMake(0.0, 0.0, swirlSide, swirlSide);
    _ambientDriftLayer.position = CGPointMake(swirlSide * 0.5, swirlSide * 0.5);

    CGFloat orb1 = swirlSide * 0.78;
    CGFloat orb2 = swirlSide * 0.74;
    CGFloat orb3 = swirlSide * 0.74;
    _cornerGlowPrimary.frame = CGRectMake(swirlSide * 0.26 - orb1 * 0.5, swirlSide * 0.28 - orb1 * 0.5, orb1, orb1);
    _cornerGlowSecondary.frame = CGRectMake(swirlSide * 0.76 - orb2 * 0.5, swirlSide * 0.34 - orb2 * 0.5, orb2, orb2);
    _cornerGlowAccent.frame = CGRectMake(swirlSide * 0.48 - orb3 * 0.5, swirlSide * 0.78 - orb3 * 0.5, orb3, orb3);
    [CATransaction commit];
    _dimVeil.frame = self.bounds;

    UIEdgeInsets safe = self.safeAreaInsets;
    CGFloat padX = MAX(20.0, MAX(safe.left, safe.right) + 16.0);
    BOOL landscape = w > h;

    /* Portrait keeps native iOS status bar; landscape desk dock hides system status bar and shows compact HUD strip */
    _statusStrip.hidden = !landscape;
    [self refreshIdleDimSchedule];

    if (landscape) {
        CGFloat reservedLeading = MAX(safe.left + 150.0, 150.0);
        CGFloat trailingMargin = MAX(20.0, safe.right + 16.0);
        CGFloat maxStatusW = MAX(140.0, w - reservedLeading - trailingMargin);
        _clockLabel.font = [UIFont monospacedDigitSystemFontOfSize:16.0 weight:UIFontWeightSemibold];

        _statusStrip.frame = CGRectMake(w - trailingMargin - maxStatusW, safe.top + 9.0, maxStatusW, 34.0);
        CGSize clkSz = [_clockLabel sizeThatFits:CGSizeMake(72.0, 26.0)];
        CGFloat clkW = ceil(clkSz.width);
        CGFloat badgeH = 17.0;
        CGSize badgeTextSz = [_notifBadgeLabel sizeThatFits:CGSizeMake(40.0, badgeH)];
        CGFloat badgeW = (_notifBadgeLabel.text.length > 1) ? MAX(21.0, ceil(badgeTextSz.width + 8.0)) : badgeH;
        CGFloat btW = 11.0;
        CGFloat wifiW = 16.0;
        CGFloat batW = 33.0;

        /* Right-aligned compact iOS cluster: [Clock] [(N) notif] [BT] [Wi-Fi] [Battery%] */
        CGFloat sx = maxStatusW;
        sx -= batW;
        _batteryIconView.frame = CGRectMake(sx, 10.0, batW, 14.0);
        sx -= (7.0 + wifiW);
        _wifiIndicatorView.frame = CGRectMake(sx, 10.5, wifiW, 13.0);
        sx -= (7.0 + btW);
        _btIndicatorView.frame = CGRectMake(sx, 9.5, btW, 15.0);
        sx -= (7.0 + badgeW);
        _notifBadgeLabel.frame = CGRectMake(sx, 8.5, badgeW, badgeH);
        sx -= (8.0 + clkW);
        _clockLabel.frame = CGRectMake(MAX(0.0, sx), 4.0, clkW, 26.0);
    }

    CGFloat topY = safe.top + (landscape ? 44.0 : 48.0);
    CGFloat bottomY = h - MAX(14.0, safe.bottom + 14.0);
    CGFloat usableW = MAX(200.0, w - padX * 2.0);
    CGFloat usableH = MAX(180.0, bottomY - topY);

    CGFloat stripH = 40.0;
    CGFloat contentH = MAX(120.0, usableH - stripH - 10.0);

    if (landscape) {
        /* Clean medium landscape thumbnail leaving generous room for controls & glow */
        CGFloat artSide = floor(MIN(contentH * 0.78, usableW * 0.33));
        artSide = MAX(124.0, MIN(artSide, 224.0));
        CGFloat artY = topY + floor((contentH - artSide) * 0.5);
        _artShadowContainer.frame = CGRectMake(padX, artY, artSide, artSide);

        CGFloat rightX = padX + artSide + 22.0;
        CGFloat rightW = MAX(180.0, padX + usableW - rightX);

        CGFloat curY = topY + 2.0;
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
        curY += 22.0;

        _setupButton.frame = CGRectMake(rightX, curY + 6.0, MIN(240.0, rightW), 44.0);

        CGFloat ctrlH = 100.0;
        CGFloat maxCtrlY = bottomY - stripH - 10.0 - ctrlH;
        CGFloat ctrlY = MIN(maxCtrlY, MAX(curY, topY + contentH - ctrlH));
        _controlsContainer.frame = CGRectMake(rightX, ctrlY, rightW, ctrlH);
    } else {
        /* Measure text heights first so portrait thumbnail fits cleanly with balanced proportions */
        CGSize titleSz = [_titleLabel sizeThatFits:CGSizeMake(usableW, 56.0)];
        CGFloat titleH = MIN(56.0, MAX(26.0, ceil(titleSz.height)));
        CGSize artistSz = [_artistLabel sizeThatFits:CGSizeMake(usableW, 42.0)];
        CGFloat artistH = MIN(42.0, MAX(20.0, ceil(artistSz.height)));
        CGFloat textBlockH = titleH + 4.0 + artistH + 4.0 + 22.0;

        CGFloat ctrlH = 104.0;
        CGFloat lowerReserved = _isDisconnected ? (54.0 + textBlockH) : (ctrlH + 16.0 + textBlockH);
        CGFloat maxArtH = contentH - lowerReserved - 16.0;
        CGFloat maxArtW = usableW - 48.0;
        CGFloat artSide = floor(MAX(116.0, MIN(MIN(maxArtW, maxArtH), 240.0)));
        CGFloat artX = floor((w - artSide) * 0.5);
        _artShadowContainer.frame = CGRectMake(artX, topY + 6.0, artSide, artSide);

        CGFloat curY = CGRectGetMaxY(_artShadowContainer.frame) + 14.0;
        _titleLabel.textAlignment = NSTextAlignmentLeft;
        _titleLabel.frame = CGRectMake(padX, curY, usableW, titleH);
        curY += titleH + 4.0;

        _artistLabel.textAlignment = NSTextAlignmentLeft;
        _artistLabel.frame = CGRectMake(padX, curY, usableW, artistH);
        curY += artistH + 4.0;

        CGFloat spinnerOffset = _bufferingSpinner.isAnimating ? 24.0 : 0.0;
        _bufferingSpinner.center = CGPointMake(padX + 10.0, curY + 10.0);
        _statusLabel.textAlignment = NSTextAlignmentLeft;
        _statusLabel.frame = CGRectMake(padX + spinnerOffset, curY, usableW - spinnerOffset, 20.0);
        curY += 22.0;

        _setupButton.frame = CGRectMake(padX, MIN(bottomY - stripH - 52.0, curY + 6.0), usableW, 44.0);

        CGFloat maxCtrlY = bottomY - stripH - 8.0 - ctrlH;
        CGFloat ctrlY = MIN(maxCtrlY, MAX(curY + 4.0, maxCtrlY));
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

    CGFloat btnY = 46.0;
    CGFloat playD = 54.0;
    CGFloat sideD = 42.0;
    CGFloat centerX = floor(cw * 0.5);
    _playButton.frame = CGRectMake(centerX - playD * 0.5, btnY, playD, playD);
    _playButton.layer.cornerRadius = playD * 0.5;
    _prevButton.frame = CGRectMake(CGRectGetMinX(_playButton.frame) - 24.0 - sideD, btnY + (playD - sideD) * 0.5, sideD, sideD);
    _nextButton.frame = CGRectMake(CGRectGetMaxX(_playButton.frame) + 24.0, btnY + (playD - sideD) * 0.5, sideD, sideD);

    /* Bottom strip: Custom App-Gain Volume Slider + AirPlay Route Picker + contextual PiP buttons */
    _bottomStrip.frame = CGRectMake(padX, bottomY - stripH, usableW, stripH);
    CGFloat rightEdge = usableW;
    if (!_returnButton.hidden) {
        CGSize rsz = [_returnButton sizeThatFits:CGSizeMake(120.0, 36.0)];
        CGFloat rw = MAX(72.0, MIN(114.0, ceil(rsz.width)));
        _returnButton.frame = CGRectMake(rightEdge - rw, 2.0, rw, 36.0);
        rightEdge -= (rw + 8.0);
    }
    if (!_videoFocusButton.hidden) {
        CGSize vsz = [_videoFocusButton sizeThatFits:CGSizeMake(120.0, 36.0)];
        CGFloat vw = MAX(88.0, MIN(116.0, ceil(vsz.width)));
        _videoFocusButton.frame = CGRectMake(rightEdge - vw, 2.0, vw, 36.0);
        rightEdge -= (vw + 8.0);
    }
    if (!_offloadButton.hidden) {
        CGSize osz = [_offloadButton sizeThatFits:CGSizeMake(140.0, 34.0)];
        CGFloat ow = MAX(96.0, MIN(124.0, ceil(osz.width)));
        _offloadButton.frame = CGRectMake(rightEdge - ow, 3.0, ow, 34.0);
        rightEdge -= (ow + 8.0);
    }
    CGFloat routeSz = 34.0;
    _routePicker.frame = CGRectMake(rightEdge - routeSz, 3.0, routeSz, routeSz);
    rightEdge -= (routeSz + 10.0);

    CGFloat minSz = 16.0;
    CGFloat maxSz = 18.0;
    _volMinIcon.frame = CGRectMake(0.0, (stripH - minSz) * 0.5, minSz, minSz);
    _volMaxIcon.frame = CGRectMake(MAX(minSz + 40.0, rightEdge - maxSz), (stripH - maxSz) * 0.5, maxSz, maxSz);
    CGFloat sliderX = minSz + 8.0;
    CGFloat sliderW = MAX(40.0, CGRectGetMinX(_volMaxIcon.frame) - 8.0 - sliderX);
    _volumeSlider.frame = CGRectMake(sliderX, 6.0, sliderW, 28.0);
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
        _statusLabel.text = @"";
        _statusLabel.textColor = [UIColor colorWithWhite:1.0 alpha:0.60];
        _setupButton.hidden = NO;
        _controlsContainer.hidden = YES;
        _videoFocusButton.hidden = YES;
        _returnButton.hidden = YES;
        _offloadButton.hidden = YES;
        _offloadPending = NO;
        _offloadErrorText = nil;
        if (_lastValidTitle.length == 0) {
            [self setLabel:_titleLabel textSmoothly:@"Not Connected"];
            [self setLabel:_artistLabel textSmoothly:@"Connect over USB or pair over Wi-Fi in Settings."];
            [self updateArtworkBase64:nil forceReset:YES];
        }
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

    if (independent) {
        _offloadPending = NO;
        _offloadErrorText = nil;
    }

    if (errorText.length) {
        _offloadPending = NO;
        _statusLabel.text = errorText;
        _statusLabel.textColor = [UIColor colorWithRed:1.0 green:0.44 blue:0.42 alpha:1.0];
    } else if (_offloadErrorText.length) {
        _statusLabel.text = _offloadErrorText;
        _statusLabel.textColor = [UIColor colorWithRed:1.0 green:0.44 blue:0.42 alpha:1.0];
    } else if (_offloadPending || [stage isEqualToString:@"validating"] || [stage isEqualToString:@"connecting"]) {
        [_bufferingSpinner startAnimating];
        _statusLabel.text = @"Đang lấy video sang iPhone…";
        _statusLabel.textColor = [UIColor colorWithRed:0.45 green:0.80 blue:1.0 alpha:1.0];
    } else if (buffering || [stage isEqualToString:@"ready"]) {
        [_bufferingSpinner startAnimating];
        _statusLabel.text = @"Đang đệm video…";
        _statusLabel.textColor = [UIColor colorWithRed:0.45 green:0.80 blue:1.0 alpha:1.0];
    } else if (independent) {
        _statusLabel.text = [BTTheme displayModeName:BTNowStr(snap[@"mode"], @"DirectInternet")];
        _statusLabel.textColor = [UIColor colorWithWhite:1.0 alpha:0.78];
    } else {
        _statusLabel.text = @"";
        _statusLabel.textColor = [UIColor colorWithWhite:1.0 alpha:0.60];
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
    _offloadButton.hidden = !connected || independent || !hasSession;
    _offloadButton.enabled = !_offloadPending;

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
    if ([_artworkKey isEqualToString:b64] && _artworkView.image != nil) return;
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
    [_paletteCache removeAllObjects];
}

- (void)traitCollectionDidChange:(UITraitCollection *)previousTraitCollection {
    [super traitCollectionDidChange:previousTraitCollection];
    _videoSlotView.layer.borderColor = [BTTheme hairlineColor].CGColor;
    [_seekSlider setThumbImage:[self smallThumbImage] forState:UIControlStateNormal];
    [_volumeSlider setThumbImage:[self smallThumbImage] forState:UIControlStateNormal];
    _ambientBaseLayer.backgroundColor = [self baseAmbientCGColorForDark:BTIsDarkTrait(self)];
    [_paletteCache removeAllObjects];
    if (!_artworkView.image) {
        [self applyAmbientColors:BTDefaultAmbientColors(BTIsDarkTrait(self)) animated:NO];
    }
    [self refreshStatusStrip];
}

- (void)updateVolume:(float)value {
    if (_volumeSlider.tracking) return;
    _volumeSlider.value = fmaxf(0.0f, fminf(1.0f, isfinite(value) ? value : 1.0f));
}

- (void)volumeSliderTouchDown {
    [self resetIdleDimTimer];
}

- (void)volumeSliderChanged {
    [self resetIdleDimTimer];
    NSTimeInterval now = [NSProcessInfo processInfo].systemUptime;
    if ((now - _lastVolumeDispatchTime) < 0.05) return;
    _lastVolumeDispatchTime = now;
    if (self.onVolumeChanged) self.onVolumeChanged(_volumeSlider.value);
}

- (void)volumeSliderCommitted {
    [self resetIdleDimTimer];
    _lastVolumeDispatchTime = [NSProcessInfo processInfo].systemUptime;
    if (self.onVolumeChanged) self.onVolumeChanged(_volumeSlider.value);
}

- (NSString *)cleanSourceName:(NSString *)raw {
    if (!raw.length) return @"";
    NSString *first = [raw componentsSeparatedByString:@"!"].firstObject ?: raw;
    if ([first.lowercaseString hasSuffix:@".exe"]) {
        first = [first substringToIndex:first.length - 4];
    }
    NSArray<NSString *> *known = @[
        @"Thorium", @"Spotify", @"Chrome", @"Edge", @"Firefox",
        @"Brave", @"Vivaldi", @"Opera", @"CocCoc", @"Arc", @"Zen",
        @"VLC", @"PotPlayer", @"mpv", @"YouTube", @"Apple Music"
    ];
    for (NSString *app in known) {
        if ([first rangeOfString:app options:NSCaseInsensitiveSearch].location != NSNotFound) {
            return app;
        }
    }
    NSRange dotRange = [first rangeOfString:@"."];
    if (dotRange.location != NSNotFound && dotRange.location > 0) {
        NSString *prefix = [first substringToIndex:dotRange.location];
        NSCharacterSet *nonAlpha = [[NSCharacterSet letterCharacterSet] invertedSet];
        if (prefix.length >= 3 && prefix.length <= 18 && [prefix rangeOfCharacterFromSet:nonAlpha].location == NSNotFound) {
            return prefix;
        }
        return @"";
    }
    if (first.length >= 12 && [first rangeOfString:@" "].location == NSNotFound) {
        return @"";
    }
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

- (void)offloadToPhoneTapped {
    if (_offloadPending) return;
    [self setOffloadPending:YES message:@"Đang lấy video sang iPhone…"];
    if (self.onOffloadToPhoneTapped) self.onOffloadToPhoneTapped();
}

- (void)setOffloadPending:(BOOL)pending message:(nullable NSString *)message {
    [_offloadTimeoutTimer invalidate];
    _offloadTimeoutTimer = nil;
    _offloadPending = pending;
    _offloadButton.enabled = !pending;
    if (pending) {
        _offloadErrorText = nil;
        [_bufferingSpinner startAnimating];
        _statusLabel.text = message.length ? message : @"Đang lấy video sang iPhone…";
        _statusLabel.textColor = [UIColor colorWithRed:0.45 green:0.80 blue:1.0 alpha:1.0];
        __weak typeof(self) weakSelf = self;
        _offloadTimeoutTimer = [NSTimer scheduledTimerWithTimeInterval:18.0 repeats:NO block:^(NSTimer *timer) {
            (void)timer;
            BTNowPlayingView *strong = weakSelf;
            if (!strong || !strong->_offloadPending) return;
            [strong setOffloadPending:NO message:@"Hết thời gian chờ lấy video — thử lại hoặc mở video YouTube khác."];
        }];
    } else {
        [_bufferingSpinner stopAnimating];
        if (message.length) {
            _offloadErrorText = [message copy];
            _statusLabel.text = message;
            _statusLabel.textColor = [UIColor colorWithRed:1.0 green:0.44 blue:0.42 alpha:1.0];
        } else {
            _offloadErrorText = nil;
        }
    }
    [self setNeedsLayout];
}

@end
