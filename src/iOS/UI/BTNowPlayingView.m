#import "BTNowPlayingView.h"
#import "BTTheme.h"
#import <AVKit/AVKit.h>
#import <MediaPlayer/MediaPlayer.h>
#import <ImageIO/ImageIO.h>

static NSString *BTNowStr(id val, NSString *fallback) {
    return [val isKindOfClass:NSString.class] ? val : fallback;
}

static double BTNowNum(id val) {
    return [val isKindOfClass:NSNumber.class] ? [val doubleValue] : 0.0;
}

@implementation BTNowPlayingView {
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
        _isDisconnected = YES;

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
        _seekSlider.minimumTrackTintColor = [BTTheme textPrimary];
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
    }
    return self;
}

- (void)dealloc {
    [_progressTimer invalidate];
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

- (void)traitCollectionDidChange:(UITraitCollection *)previousTraitCollection {
    [super traitCollectionDidChange:previousTraitCollection];
    _videoSlotView.layer.borderColor = [BTTheme hairlineColor].CGColor;
    [_seekSlider setThumbImage:[self smallThumbImage] forState:UIControlStateNormal];
}

- (void)layoutSubviews {
    [super layoutSubviews];

    UIEdgeInsets safe = self.safeAreaInsets;
    CGFloat w = self.bounds.size.width;
    CGFloat h = self.bounds.size.height;
    CGFloat padX = MAX(20.0, MAX(safe.left, safe.right) + 16.0);
    CGFloat topY = safe.top + 52.0;
    CGFloat bottomY = h - MAX(14.0, safe.bottom + 10.0);
    CGFloat usableW = MAX(200.0, w - padX * 2.0);
    CGFloat usableH = MAX(180.0, bottomY - topY);
    BOOL landscape = w > h;

    CGFloat stripH = 44.0;
    CGFloat contentH = MAX(120.0, usableH - stripH - 12.0);

    if (landscape) {
        /* Side-by-side compact layout (works cleanly on iPhone 6 landscape 667x375) */
        CGFloat artSide = floor(MIN(contentH - 8.0, usableW * 0.36));
        artSide = MAX(120.0, MIN(artSide, 260.0));
        CGFloat artY = topY + floor((contentH - artSide) * 0.5);
        _artShadowContainer.frame = CGRectMake(padX, artY, artSide, artSide);

        CGFloat rightX = padX + artSide + 24.0;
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
        _titleLabel.text = @"Not Connected";
        _artistLabel.text = @"Connect over USB or pair over Wi-Fi in Settings.";
        _statusLabel.text = @"";
        _statusLabel.textColor = [BTTheme textMuted];
        _setupButton.hidden = NO;
        _controlsContainer.hidden = YES;
        _videoFocusButton.hidden = YES;
        _returnButton.hidden = YES;
        [self updateArtworkBase64:nil];
        [self setNeedsLayout];
        return;
    }

    _setupButton.hidden = YES;
    _controlsContainer.hidden = NO;

    NSString *title = independent ? BTNowStr(snap[@"title"], @"External PiP") : BTNowStr(session[@"title"], @"");
    NSString *artist = independent ? BTNowStr(snap[@"artist"], @"Playing on iPhone") : BTNowStr(session[@"artist"], @"");
    NSString *source = independent ? @"iPhone" : [self cleanSourceName:BTNowStr(session[@"source"], @"")];
    BOOL hasSession = title.length > 0;

    _titleLabel.text = hasSession ? title : @"Nothing Playing";
    if (hasSession) {
        _artistLabel.text = artist.length
            ? (source.length ? [NSString stringWithFormat:@"%@ · %@", artist, source] : artist)
            : (source.length ? source : @"PC Media");
    } else {
        _artistLabel.text = @"Start music or video on your PC.";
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
    [self updateArtworkBase64:artB64];
    [self setNeedsLayout];
}

- (void)interpolateTimeline {
    if (!_isPlaying || _anchorDuration <= 0.5 || _seekSlider.tracking) return;
    double elapsed = MAX(0.0, MIN(4.0, CACurrentMediaTime() - _anchorTimestamp));
    double pos = MIN(_anchorDuration, _anchorPosition + elapsed);
    _seekSlider.value = (float)pos;
    _elapsedLabel.text = [BTTheme formatDuration:pos];
}

- (void)updateArtworkBase64:(NSString *)b64 {
    if (!b64.length) {
        if (_artworkKey != nil) {
            _artworkKey = nil;
            _artworkView.image = nil;
            _placeholderGlyph.hidden = NO;
        }
        return;
    }
    if ([_artworkKey isEqualToString:b64]) return;
    _artworkKey = [b64 copy];

    __weak typeof(self) weakSelf = self;
    NSString *token = _artworkKey;
    dispatch_async(_artQueue, ^{
        NSData *data = [[NSData alloc] initWithBase64EncodedString:token options:NSDataBase64DecodingIgnoreUnknownCharacters];
        UIImage *img = data.length ? [UIImage imageWithData:data] : nil;
        dispatch_async(dispatch_get_main_queue(), ^{
            BTNowPlayingView *strong = weakSelf;
            if (!strong || ![strong->_artworkKey isEqualToString:token]) return;
            strong->_artworkView.image = img;
            strong->_placeholderGlyph.hidden = (img != nil);
        });
    });
}

- (void)clearArtworkCache {
    _artworkKey = nil;
    _artworkView.image = nil;
    _placeholderGlyph.hidden = NO;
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
