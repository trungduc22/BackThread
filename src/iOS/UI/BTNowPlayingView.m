#import "BTNowPlayingView.h"
#import "BTTheme.h"
#import <AVKit/AVKit.h>
#import <MediaPlayer/MediaPlayer.h>
#import <ImageIO/ImageIO.h>
#include "../../Shared/UI/bt_palette.h"

static NSString *BTNowStr(id val, NSString *fallback) {
    return [val isKindOfClass:NSString.class] ? val : fallback;
}

static double BTNowNum(id val) {
    return [val isKindOfClass:NSNumber.class] ? [val doubleValue] : 0.0;
}

static const NSTimeInterval kAmbientIdleDelaySeconds = 6.0;
static const NSTimeInterval kAmbientDimDurationSeconds = 1.0;
static const NSTimeInterval kAmbientWakeDurationSeconds = 0.35;

@implementation BTNowPlayingView {
    CAGradientLayer *_bgGradient;
    CAGradientLayer *_vignetteLayer;

    UIView *_artShadowContainer;
    UIView *_videoSlotView;
    UIImageView *_artworkView;
    UIImageView *_placeholderGlyph;

    UILabel *_eyebrowLabel;
    UILabel *_titleLabel;
    UILabel *_artistLabel;
    UILabel *_subtitleLabel;

    UISlider *_seekSlider;
    UILabel *_elapsedLabel;
    UILabel *_durationLabel;

    UIView *_controlsContainer;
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
    NSString *_trackKey;
    BOOL _isPlaying;

    BTColor _primaryColor;
    BTColor _secondaryColor;
    BOOL _ambientDimmed;
    NSTimer *_idleDimTimer;
    NSTimer *_progressTimer;
    double _anchorPosition;
    double _anchorDuration;
    double _anchorTimestamp;
    BOOL _independentMode;
}

- (instancetype)initWithFrame:(CGRect)frame {
    if ((self = [super initWithFrame:frame])) {
        self.backgroundColor = [BTTheme canvasColor];
        _artQueue = dispatch_queue_create("app.backthread.artwork.decode", DISPATCH_QUEUE_SERIAL);
        _primaryColor = (BTColor){0.12, 0.38, 0.46};
        _secondaryColor = (BTColor){0.22, 0.17, 0.42};

        /* Full-bleed Spotify TV 2-color diagonal blend backdrop */
        _bgGradient = [CAGradientLayer layer];
        _bgGradient.startPoint = CGPointMake(0.0, 0.0);
        _bgGradient.endPoint = CGPointMake(1.0, 1.0);
        _bgGradient.colors = [self gradientColorsDimmed:NO];
        [self.layer addSublayer:_bgGradient];

        /* Subtle bottom radial-like vignette for text readability */
        _vignetteLayer = [CAGradientLayer layer];
        _vignetteLayer.startPoint = CGPointMake(0.5, 0.0);
        _vignetteLayer.endPoint = CGPointMake(0.5, 1.0);
        _vignetteLayer.colors = @[
            (id)[UIColor colorWithWhite:0 alpha:0.06].CGColor,
            (id)[UIColor colorWithWhite:0 alpha:0.26].CGColor
        ];
        [self.layer addSublayer:_vignetteLayer];

        /* Left: large rounded album art with soft Spotify TV elevation shadow */
        _artShadowContainer = [UIView new];
        _artShadowContainer.backgroundColor = [UIColor clearColor];
        _artShadowContainer.layer.shadowColor = [UIColor blackColor].CGColor;
        _artShadowContainer.layer.shadowOpacity = 0.55f;
        _artShadowContainer.layer.shadowRadius = 22.0;
        _artShadowContainer.layer.shadowOffset = CGSizeMake(0, 12);
        [self addSubview:_artShadowContainer];

        _videoSlotView = [UIView new];
        _videoSlotView.backgroundColor = [UIColor colorWithWhite:1 alpha:0.06];
        _videoSlotView.layer.cornerRadius = 16;
        _videoSlotView.layer.borderWidth = 1.0 / UIScreen.mainScreen.scale;
        _videoSlotView.layer.borderColor = [UIColor colorWithWhite:1 alpha:0.12].CGColor;
        _videoSlotView.clipsToBounds = YES;
        [_artShadowContainer addSubview:_videoSlotView];

        _artworkView = [UIImageView new];
        _artworkView.backgroundColor = [UIColor clearColor];
        _artworkView.contentMode = UIViewContentModeScaleAspectFill;
        _artworkView.clipsToBounds = YES;
        _artworkView.userInteractionEnabled = YES;
        [_videoSlotView addSubview:_artworkView];

        _placeholderGlyph = [[UIImageView alloc] initWithImage:[BTTheme glyphNamed:@"music" size:54]];
        _placeholderGlyph.tintColor = [UIColor colorWithWhite:1 alpha:0.28];
        _placeholderGlyph.contentMode = UIViewContentModeCenter;
        [_videoSlotView addSubview:_placeholderGlyph];

        for (NSNumber *dir in @[@(UISwipeGestureRecognizerDirectionLeft), @(UISwipeGestureRecognizerDirectionRight)]) {
            UISwipeGestureRecognizer *swipe = [[UISwipeGestureRecognizer alloc] initWithTarget:self action:@selector(artworkSwiped:)];
            swipe.direction = dir.unsignedIntegerValue;
            [_videoSlotView addGestureRecognizer:swipe];
        }

        /* Right: Spotify TV typography + seek + large clean vector transport */
        _eyebrowLabel = [BTTheme labelWithSize:11 weight:UIFontWeightBold color:[UIColor colorWithWhite:1 alpha:0.74]];
        _eyebrowLabel.text = @"BACKTHREAD  ·  NOW PLAYING";
        [self addSubview:_eyebrowLabel];

        _titleLabel = [BTTheme labelWithSize:28 weight:UIFontWeightBold color:[UIColor whiteColor]];
        _titleLabel.numberOfLines = 2;
        _titleLabel.lineBreakMode = NSLineBreakByTruncatingTail;
        _titleLabel.text = @"Ready when you are";
        [self addSubview:_titleLabel];

        _artistLabel = [BTTheme labelWithSize:16 weight:UIFontWeightMedium color:[UIColor colorWithWhite:1 alpha:0.78]];
        _artistLabel.numberOfLines = 1;
        _artistLabel.lineBreakMode = NSLineBreakByTruncatingTail;
        _artistLabel.text = @"Play media on Windows or hand off video";
        [self addSubview:_artistLabel];

        _subtitleLabel = [BTTheme labelWithSize:12 weight:UIFontWeightRegular color:[UIColor colorWithWhite:1 alpha:0.54]];
        _subtitleLabel.numberOfLines = 1;
        _subtitleLabel.text = @"Live PCM audio bridge ready";
        [self addSubview:_subtitleLabel];

        _controlsContainer = [UIView new];
        [self addSubview:_controlsContainer];

        _seekSlider = [UISlider new];
        _seekSlider.enabled = NO;
        _seekSlider.minimumTrackTintColor = [UIColor whiteColor];
        _seekSlider.maximumTrackTintColor = [UIColor colorWithWhite:1 alpha:0.22];
        [_seekSlider setThumbImage:[self smallThumbImage] forState:UIControlStateNormal];
        [_seekSlider addTarget:self action:@selector(seekStarted) forControlEvents:UIControlEventTouchDown];
        [_seekSlider addTarget:self action:@selector(commitSeek) forControlEvents:UIControlEventTouchUpInside | UIControlEventTouchUpOutside | UIControlEventTouchCancel];
        [_controlsContainer addSubview:_seekSlider];

        _elapsedLabel = [BTTheme labelWithSize:11 weight:UIFontWeightMedium color:[UIColor colorWithWhite:1 alpha:0.68]];
        _elapsedLabel.font = [UIFont monospacedDigitSystemFontOfSize:11 weight:UIFontWeightMedium];
        _elapsedLabel.text = @"0:00";
        [_controlsContainer addSubview:_elapsedLabel];

        _durationLabel = [BTTheme labelWithSize:11 weight:UIFontWeightMedium color:[UIColor colorWithWhite:1 alpha:0.68]];
        _durationLabel.font = [UIFont monospacedDigitSystemFontOfSize:11 weight:UIFontWeightMedium];
        _durationLabel.textAlignment = NSTextAlignmentRight;
        _durationLabel.text = @"0:00";
        [_controlsContainer addSubview:_durationLabel];

        _prevButton = [UIButton buttonWithType:UIButtonTypeSystem];
        [_prevButton setImage:[BTTheme glyphNamed:@"previous" size:24] forState:UIControlStateNormal];
        _prevButton.tintColor = [UIColor colorWithWhite:1 alpha:0.86];
        _prevButton.accessibilityLabel = @"Previous track";
        [_prevButton addTarget:self action:@selector(prevTapped) forControlEvents:UIControlEventTouchUpInside];
        [_controlsContainer addSubview:_prevButton];

        _playButton = [UIButton buttonWithType:UIButtonTypeSystem];
        [_playButton setImage:[BTTheme glyphNamed:@"play" size:26] forState:UIControlStateNormal];
        _playButton.tintColor = [UIColor colorWithRed:0.06 green:0.08 blue:0.11 alpha:1.0];
        _playButton.backgroundColor = [UIColor whiteColor];
        _playButton.layer.cornerRadius = 29;
        _playButton.accessibilityLabel = @"Play";
        [_playButton addTarget:self action:@selector(playTapped) forControlEvents:UIControlEventTouchUpInside];
        [_controlsContainer addSubview:_playButton];

        _nextButton = [UIButton buttonWithType:UIButtonTypeSystem];
        [_nextButton setImage:[BTTheme glyphNamed:@"next" size:24] forState:UIControlStateNormal];
        _nextButton.tintColor = [UIColor colorWithWhite:1 alpha:0.86];
        _nextButton.accessibilityLabel = @"Next track";
        [_nextButton addTarget:self action:@selector(nextTapped) forControlEvents:UIControlEventTouchUpInside];
        [_controlsContainer addSubview:_nextButton];
        _prevButton.enabled = _playButton.enabled = _nextButton.enabled = NO;

        /* Quiet bottom utility strip (volume + route picker + PiP action buttons when active) */
        _bottomStrip = [UIView new];
        [self addSubview:_bottomStrip];

        _volumeView = [[MPVolumeView alloc] initWithFrame:CGRectZero];
        _volumeView.tintColor = [UIColor whiteColor];
        _volumeView.alpha = 0.72;
        [_bottomStrip addSubview:_volumeView];

        _routePicker = [[AVRoutePickerView alloc] initWithFrame:CGRectZero];
        _routePicker.tintColor = [UIColor colorWithWhite:1 alpha:0.82];
        _routePicker.activeTintColor = [BTTheme accentTeal];
        [_bottomStrip addSubview:_routePicker];

        _videoFocusButton = [BTTheme primaryButtonWithTitle:@"Open PiP" target:self action:@selector(openVideoFocus)];
        _videoFocusButton.layer.cornerRadius = 16;
        _videoFocusButton.hidden = YES;
        [_bottomStrip addSubview:_videoFocusButton];

        _returnButton = [BTTheme pillButtonWithTitle:@"Return to PC" target:self action:@selector(returnToWindows)];
        _returnButton.backgroundColor = [UIColor colorWithWhite:1 alpha:0.14];
        _returnButton.layer.borderColor = [UIColor colorWithWhite:1 alpha:0.20].CGColor;
        _returnButton.layer.cornerRadius = 16;
        _returnButton.hidden = YES;
        [_bottomStrip addSubview:_returnButton];

        __weak typeof(self) weakSelf = self;
        _progressTimer = [NSTimer scheduledTimerWithTimeInterval:0.5 repeats:YES block:^(NSTimer *timer) {
            (void)timer;
            [weakSelf interpolateTimeline];
        }];
        [self scheduleAmbientDim];
    }
    return self;
}

- (void)dealloc {
    [_idleDimTimer invalidate];
    [_progressTimer invalidate];
}

- (UIImage *)smallThumbImage {
    CGSize sz = CGSizeMake(14, 14);
    UIGraphicsImageRenderer *r = [[UIGraphicsImageRenderer alloc] initWithSize:sz];
    return [r imageWithActions:^(UIGraphicsImageRendererContext *ctx) {
        [[UIColor whiteColor] setFill];
        CGContextFillEllipseInRect(ctx.CGContext, CGRectMake(1, 1, 12, 12));
    }];
}

- (UIView *)hitTest:(CGPoint)point withEvent:(UIEvent *)event {
    UIView *hit = [super hitTest:point withEvent:event];
    if (hit) {
        [self wakeFromAmbientDim];
    }
    return hit;
}

- (NSArray *)gradientColorsDimmed:(BOOL)dimmed {
    /*
     * Blend primary + secondary artwork colors:
     * - Bright: vivid Spotify TV ambience
     * - Dimmed: darker, calm desk mood after idle — still clearly preserves both colors!
     */
    double gain = dimmed ? 0.21 : 0.48;
    double baseLift = dimmed ? 0.022 : 0.045;
    UIColor *c1 = [UIColor colorWithRed:MIN(1.0, baseLift + _primaryColor.r * gain)
                                  green:MIN(1.0, baseLift + _primaryColor.g * gain)
                                   blue:MIN(1.0, baseLift + _primaryColor.b * gain)
                                  alpha:1.0];
    UIColor *c2 = [UIColor colorWithRed:MIN(1.0, baseLift * 0.85 + _secondaryColor.r * (gain * 0.90))
                                  green:MIN(1.0, baseLift * 0.85 + _secondaryColor.g * (gain * 0.90))
                                   blue:MIN(1.0, baseLift * 0.85 + _secondaryColor.b * (gain * 0.90))
                                  alpha:1.0];
    return @[(id)c1.CGColor, (id)c2.CGColor];
}

- (void)applyAmbientStateDimmed:(BOOL)dimmed duration:(NSTimeInterval)duration {
    _ambientDimmed = dimmed;
    NSArray *targetColors = [self gradientColorsDimmed:dimmed];
    NSArray *fromColors = ((CAGradientLayer *)_bgGradient.presentationLayer).colors ?: _bgGradient.colors;

    [_bgGradient removeAnimationForKey:@"ambientColors"];
    [CATransaction begin];
    [CATransaction setDisableActions:YES];
    _bgGradient.colors = targetColors;
    [CATransaction commit];

    if (duration > 0 && !UIAccessibilityIsReduceMotionEnabled()) {
        CABasicAnimation *anim = [CABasicAnimation animationWithKeyPath:@"colors"];
        anim.fromValue = fromColors;
        anim.toValue = targetColors;
        anim.duration = duration;
        anim.timingFunction = [CAMediaTimingFunction functionWithName:kCAMediaTimingFunctionEaseInEaseOut];
        [_bgGradient addAnimation:anim forKey:@"ambientColors"];
    }

    CGFloat chromeAlpha = dimmed ? 0.46 : 1.0;
    CGFloat mainAlpha = dimmed ? 0.86 : 1.0;
    void (^updates)(void) = ^{
        self->_bottomStrip.alpha = chromeAlpha;
        self->_subtitleLabel.alpha = dimmed ? 0.38 : 0.60;
        self->_eyebrowLabel.alpha = dimmed ? 0.55 : 0.82;
        self->_artShadowContainer.alpha = mainAlpha;
        self->_controlsContainer.alpha = dimmed ? 0.72 : 1.0;
    };
    if (duration > 0 && !UIAccessibilityIsReduceMotionEnabled()) {
        [UIView animateWithDuration:duration delay:0 options:UIViewAnimationOptionCurveEaseInOut | UIViewAnimationOptionAllowUserInteraction animations:updates completion:nil];
    } else {
        updates();
    }

    if (self.onAmbientDimChanged) {
        self.onAmbientDimChanged(dimmed);
    }
}

- (void)scheduleAmbientDim {
    [_idleDimTimer invalidate];
    __weak typeof(self) weakSelf = self;
    _idleDimTimer = [NSTimer scheduledTimerWithTimeInterval:kAmbientIdleDelaySeconds repeats:NO block:^(NSTimer *timer) {
        (void)timer;
        BTNowPlayingView *strong = weakSelf;
        if (!strong || strong->_seekSlider.tracking) return;
        [strong applyAmbientStateDimmed:YES duration:kAmbientDimDurationSeconds];
    }];
}

- (void)wakeFromAmbientDim {
    if (_ambientDimmed) {
        [self applyAmbientStateDimmed:NO duration:kAmbientWakeDurationSeconds];
    }
    [self scheduleAmbientDim];
}

- (void)layoutSubviews {
    [super layoutSubviews];
    [CATransaction begin];
    [CATransaction setDisableActions:YES];
    _bgGradient.frame = self.bounds;
    _vignetteLayer.frame = self.bounds;
    [CATransaction commit];

    UIEdgeInsets safe = self.safeAreaInsets;
    CGFloat w = self.bounds.size.width;
    CGFloat h = self.bounds.size.height;
    CGFloat leftPad = MAX(24.0, safe.left + 16.0);
    CGFloat rightPad = MAX(24.0, safe.right + 16.0);
    CGFloat topPad = MAX(46.0, safe.top + 38.0);
    CGFloat bottomPad = MAX(14.0, safe.bottom + 10.0);
    CGFloat usableW = MAX(200.0, w - leftPad - rightPad);
    CGFloat usableH = MAX(180.0, h - topPad - bottomPad);
    BOOL landscape = w >= h;

    CGFloat stripH = 38.0;
    CGFloat contentH = MAX(120.0, usableH - stripH - 10.0);

    if (landscape) {
        CGFloat artSize = MIN(248.0, MIN(contentH - 8.0, usableW * 0.38));
        CGFloat groupW = MIN(usableW, artSize + 36.0 + 420.0);
        CGFloat originX = leftPad + (usableW - groupW) * 0.5;
        CGFloat artY = topPad + (contentH - artSize) * 0.5;

        _artShadowContainer.frame = CGRectMake(originX, artY, artSize, artSize);
        _videoSlotView.frame = _artShadowContainer.bounds;
        _artworkView.frame = _videoSlotView.bounds;
        _placeholderGlyph.frame = _videoSlotView.bounds;

        CGFloat rx = originX + artSize + 32.0;
        CGFloat rw = MAX(180.0, originX + groupW - rx);
        CGFloat blockH = 216.0;
        CGFloat ry = topPad + MAX(0.0, (contentH - blockH) * 0.5);

        _eyebrowLabel.frame = CGRectMake(rx, ry, rw, 16);
        _titleLabel.frame = CGRectMake(rx, CGRectGetMaxY(_eyebrowLabel.frame) + 6, rw, 66);
        _artistLabel.frame = CGRectMake(rx, CGRectGetMaxY(_titleLabel.frame) + 2, rw, 22);
        _subtitleLabel.frame = CGRectMake(rx, CGRectGetMaxY(_artistLabel.frame) + 2, rw, 16);

        _controlsContainer.frame = CGRectMake(rx, CGRectGetMaxY(_subtitleLabel.frame) + 10, rw, 98);
    } else {
        CGFloat artSize = MIN(260.0, MIN(usableW - 24.0, contentH * 0.44));
        CGFloat artX = leftPad + (usableW - artSize) * 0.5;
        CGFloat artY = topPad + 8.0;

        _artShadowContainer.frame = CGRectMake(artX, artY, artSize, artSize);
        _videoSlotView.frame = _artShadowContainer.bounds;
        _artworkView.frame = _videoSlotView.bounds;
        _placeholderGlyph.frame = _videoSlotView.bounds;

        CGFloat ry = CGRectGetMaxY(_artShadowContainer.frame) + 18.0;
        _eyebrowLabel.frame = CGRectMake(leftPad, ry, usableW, 16);
        _titleLabel.frame = CGRectMake(leftPad, CGRectGetMaxY(_eyebrowLabel.frame) + 6, usableW, 64);
        _artistLabel.frame = CGRectMake(leftPad, CGRectGetMaxY(_titleLabel.frame) + 2, usableW, 22);
        _subtitleLabel.frame = CGRectMake(leftPad, CGRectGetMaxY(_artistLabel.frame) + 2, usableW, 16);
        _controlsContainer.frame = CGRectMake(leftPad, CGRectGetMaxY(_subtitleLabel.frame) + 12, usableW, 98);
    }

    CGFloat cw = _controlsContainer.bounds.size.width;
    _seekSlider.frame = CGRectMake(0, 0, cw, 28);
    _elapsedLabel.frame = CGRectMake(0, 26, 70, 14);
    _durationLabel.frame = CGRectMake(cw - 70, 26, 70, 14);

    CGFloat midX = cw * 0.5;
    CGFloat btnY = 40.0;
    _playButton.frame = CGRectMake(midX - 29, btnY, 58, 58);
    _prevButton.frame = CGRectMake(midX - 96, btnY + 5, 48, 48);
    _nextButton.frame = CGRectMake(midX + 48, btnY + 5, 48, 48);

    _bottomStrip.frame = CGRectMake(leftPad, h - bottomPad - stripH, usableW, stripH);
    CGFloat rightEdge = usableW;
    if (!_returnButton.hidden) {
        CGFloat bw = 112.0;
        rightEdge -= bw;
        _returnButton.frame = CGRectMake(rightEdge, 2, bw, 34);
        rightEdge -= 8.0;
    }
    if (!_videoFocusButton.hidden) {
        CGFloat bw = 96.0;
        rightEdge -= bw;
        _videoFocusButton.frame = CGRectMake(rightEdge, 2, bw, 34);
        rightEdge -= 8.0;
    }
    _routePicker.frame = CGRectMake(rightEdge - 32, 3, 32, 32);
    CGFloat volW = MIN(240.0, MAX(100.0, rightEdge - 42.0));
    _volumeView.frame = CGRectMake(0, 4, volW, 30);
}

- (void)playTapped { [self wakeFromAmbientDim]; if (self.onPlayPauseTapped) self.onPlayPauseTapped(); }
- (void)prevTapped { [self wakeFromAmbientDim]; if (self.onPreviousTapped) self.onPreviousTapped(); }
- (void)nextTapped { [self wakeFromAmbientDim]; if (self.onNextTapped) self.onNextTapped(); }
- (void)seekStarted { [self wakeFromAmbientDim]; [_idleDimTimer invalidate]; }
- (void)commitSeek { [self wakeFromAmbientDim]; if (self.onSeekCommitted) self.onSeekCommitted(_seekSlider.value); }
- (void)returnToWindows { [self wakeFromAmbientDim]; if (self.onReturnToWindowsTapped) self.onReturnToWindowsTapped(); }
- (void)openVideoFocus { [self wakeFromAmbientDim]; if (self.onOpenVideoFocusTapped) self.onOpenVideoFocusTapped(); }

- (void)artworkSwiped:(UISwipeGestureRecognizer *)swipe {
    [self wakeFromAmbientDim];
    if (swipe.direction == UISwipeGestureRecognizerDirectionLeft) {
        if (_nextButton.enabled && self.onNextTapped) self.onNextTapped();
    } else if (swipe.direction == UISwipeGestureRecognizerDirectionRight) {
        if (_prevButton.enabled && self.onPreviousTapped) self.onPreviousTapped();
    }
}

- (void)interpolateTimeline {
    if (_independentMode || !_isPlaying || _seekSlider.tracking || _anchorDuration <= 0.5) return;
    double elapsed = MIN(4.0, MAX(0.0, CACurrentMediaTime() - _anchorTimestamp));
    double pos = MIN(_anchorDuration, _anchorPosition + elapsed);
    _seekSlider.value = (float)pos;
    _elapsedLabel.text = [BTTheme formatDuration:pos];
}

- (void)updateWithHostMediaState:(NSDictionary *)hostState
                   playerSnapshot:(NSDictionary *)playerSnapshot
                     embedActive:(BOOL)embedActive
                     focusPolicy:(NSString *)focusPolicy {
    (void)focusPolicy;
    BOOL independent = [playerSnapshot[@"independentActive"] boolValue];
    BOOL transferring = [BTNowStr(playerSnapshot[@"stage"], @"") isEqualToString:@"connecting"]
        || [BTNowStr(playerSnapshot[@"stage"], @"") isEqualToString:@"buffering"];
    _independentMode = (independent || transferring || embedActive);

    if (_independentMode) {
        NSString *mode = embedActive ? @"DirectInternet" : BTNowStr(playerSnapshot[@"mode"], @"DirectInternet");
        NSString *stage = embedActive ? @"confirmed" : BTNowStr(playerSnapshot[@"stage"], @"idle");
        NSString *title = BTNowStr(playerSnapshot[@"title"], @"External PiP Media");
        NSString *artist = BTNowStr(playerSnapshot[@"artist"], @"Playing independently on iPhone");
        BOOL isPlaying = [playerSnapshot[@"isPlaying"] boolValue];
        double pos = BTNowNum(playerSnapshot[@"positionSeconds"]);
        double dur = BTNowNum(playerSnapshot[@"durationSeconds"]);
        double buf = BTNowNum(playerSnapshot[@"bufferedSeconds"]);
        BOOL hasVideo = [playerSnapshot[@"readyForDisplay"] boolValue] || [playerSnapshot[@"videoWidth"] intValue] > 0;

        _eyebrowLabel.text = [[BTTheme displayModeName:mode] uppercaseString];
        _titleLabel.text = title.length ? title : @"External PiP Media";
        _artistLabel.text = artist.length ? artist : @"Playing on iPhone";
        _subtitleLabel.text = embedActive
            ? @"YouTube nocookie embed · Tap Return to resume Windows"
            : [NSString stringWithFormat:@"%@ · Buffered %.0fs", [BTTheme displayOwnerName:@"iPhoneOwned" stage:stage], buf];

        _isPlaying = isPlaying;
        [_playButton setImage:[BTTheme glyphNamed:(isPlaying ? @"pause" : @"play") size:26] forState:UIControlStateNormal];
        _playButton.enabled = !embedActive;
        _prevButton.enabled = NO;
        _nextButton.enabled = NO;

        double maxDur = MAX(1.0, dur);
        if (!_seekSlider.tracking) {
            _seekSlider.maximumValue = (float)maxDur;
            _seekSlider.value = (float)MIN(maxDur, MAX(0.0, pos));
        }
        _seekSlider.enabled = !embedActive && dur > 0.5;
        _elapsedLabel.text = [BTTheme formatDuration:pos];
        _durationLabel.text = [BTTheme formatDuration:dur];
        _videoFocusButton.hidden = !(independent && hasVideo);
        _returnButton.hidden = NO;
        _artworkView.hidden = independent && hasVideo;
        _placeholderGlyph.hidden = _artworkView.hidden || (_artworkView.image != nil);
    } else {
        NSDictionary *session = [hostState[@"session"] isKindOfClass:NSDictionary.class] ? hostState[@"session"] : @{};
        NSString *mode = BTNowStr(hostState[@"mode"], @"LivePcm");
        NSString *provider = BTNowStr(hostState[@"provider"], BTNowStr(session[@"source"], @"WINDOWS"));
        NSString *title = BTNowStr(session[@"title"], @"");
        NSString *artist = BTNowStr(session[@"artist"], @"");
        NSString *source = BTNowStr(session[@"source"], @"");

        NSString *newTrackKey = [NSString stringWithFormat:@"%@|%@|%@", source, title, artist];
        BOOL trackChanged = ![_trackKey isEqualToString:newTrackKey];
        _trackKey = newTrackKey;

        _eyebrowLabel.text = title.length
            ? [NSString stringWithFormat:@"FROM PC  ·  %@", (source.length ? source : provider).uppercaseString]
            : @"BACKTHREAD  ·  NOW PLAYING";
        _titleLabel.text = title.length ? title : @"Ready when you are";
        _artistLabel.text = artist.length ? artist : @"Play media on Windows or hand off video";
        _subtitleLabel.text = [BTTheme displayModeName:mode];

        BOOL playing = [BTNowStr(session[@"state"], @"") isEqualToString:@"Playing"];
        _isPlaying = playing;
        [_playButton setImage:[BTTheme glyphNamed:(playing ? @"pause" : @"play") size:26] forState:UIControlStateNormal];
        _playButton.enabled = session.count > 0;
        _nextButton.enabled = BTNowNum(session[@"canNext"]) != 0;
        _prevButton.enabled = BTNowNum(session[@"canPrevious"]) != 0;

        double pos = BTNowNum(session[@"positionSeconds"]);
        double dur = BTNowNum(session[@"durationSeconds"]);
        _anchorPosition = pos;
        _anchorDuration = dur;
        _anchorTimestamp = CACurrentMediaTime();
        if (!_seekSlider.tracking) {
            _seekSlider.maximumValue = (float)MAX(1.0, dur);
            _seekSlider.value = (float)MIN(MAX(1.0, dur), MAX(0.0, pos));
        }
        _seekSlider.enabled = BTNowNum(session[@"canSeek"]) != 0;
        _elapsedLabel.text = [BTTheme formatDuration:pos];
        _durationLabel.text = dur > 0.5 ? [BTTheme formatDuration:dur] : @"—:—";
        _videoFocusButton.hidden = YES;
        _returnButton.hidden = YES;
        _artworkView.hidden = NO;

        [self updateArtworkWithBase64:session[@"artworkBase64"] trackChanged:trackChanged];
    }

    [self setNeedsLayout];
}

- (void)extractPaletteFromImage:(UIImage *)image {
    BTColor colors[2];
    uint8_t pixels[32 * 32 * 4] = {0};
    if (image && image.CGImage) {
        CGColorSpaceRef space = CGColorSpaceCreateDeviceRGB();
        CGContextRef ctx = space ? CGBitmapContextCreate(pixels, 32, 32, 8, 128, space, kCGImageAlphaPremultipliedLast | kCGBitmapByteOrder32Big) : NULL;
        if (space) CGColorSpaceRelease(space);
        if (ctx) {
            CGContextDrawImage(ctx, CGRectMake(0, 0, 32, 32), image.CGImage);
            CGContextRelease(ctx);
        }
        bt_art_palette(pixels, 1024, colors);
    } else {
        bt_art_palette(NULL, 0, colors);
    }

    _primaryColor = colors[0];
    _secondaryColor = colors[1];

    UIColor *accent = [UIColor colorWithRed:0.55 + (_primaryColor.r + _secondaryColor.r) * 0.22
                                      green:0.55 + (_primaryColor.g + _secondaryColor.g) * 0.22
                                       blue:0.55 + (_primaryColor.b + _secondaryColor.b) * 0.22
                                      alpha:1.0];
    _seekSlider.minimumTrackTintColor = accent;
    _eyebrowLabel.textColor = [accent colorWithAlphaComponent:0.88];

    /* Brighten vividly on track/artwork change, then smoothly dim over 1.0s after idle */
    [self applyAmbientStateDimmed:NO duration:0.65];
    [self scheduleAmbientDim];
}

- (void)updateArtworkWithBase64:(id)artValue trackChanged:(BOOL)trackChanged {
    if (![artValue isKindOfClass:NSString.class] || [artValue length] == 0 || [artValue length] > 32000) {
        BOOL hadArt = (_artworkKey != nil || _artworkView.image != nil);
        _artworkKey = nil;
        _artworkView.image = nil;
        _placeholderGlyph.hidden = _artworkView.hidden;
        if (hadArt || trackChanged) {
            [self extractPaletteFromImage:nil];
        }
        return;
    }
    NSString *art = (NSString *)artValue;
    if ([_artworkKey isEqualToString:art]) {
        if (trackChanged) [self wakeFromAmbientDim];
        return;
    }
    _artworkKey = [art copy];
    NSString *keySnapshot = _artworkKey;

    __weak typeof(self) weakSelf = self;
    dispatch_async(_artQueue, ^{
        NSData *data = [[NSData alloc] initWithBase64EncodedString:keySnapshot options:0];
        UIImage *decoded = nil;
        if (data) {
            CGImageSourceRef source = CGImageSourceCreateWithData((__bridge CFDataRef)data, NULL);
            if (source) {
                NSDictionary *options = @{
                    (id)kCGImageSourceCreateThumbnailFromImageAlways: @YES,
                    (id)kCGImageSourceThumbnailMaxPixelSize: @256,
                    (id)kCGImageSourceCreateThumbnailWithTransform: @YES
                };
                CGImageRef cgImg = CGImageSourceCreateThumbnailAtIndex(source, 0, (__bridge CFDictionaryRef)options);
                if (cgImg) {
                    decoded = [UIImage imageWithCGImage:cgImg];
                    CGImageRelease(cgImg);
                }
                CFRelease(source);
            }
        }
        dispatch_async(dispatch_get_main_queue(), ^{
            BTNowPlayingView *strong = weakSelf;
            if (!strong || ![strong->_artworkKey isEqualToString:keySnapshot]) return;
            strong->_artworkView.image = decoded;
            strong->_placeholderGlyph.hidden = (decoded != nil) || strong->_artworkView.hidden;
            [strong extractPaletteFromImage:decoded];
        });
    });
}

- (void)clearArtworkCache {
    _artworkKey = nil;
    _artworkView.image = nil;
    _placeholderGlyph.hidden = _artworkView.hidden;
    [self extractPaletteFromImage:nil];
}

@end
