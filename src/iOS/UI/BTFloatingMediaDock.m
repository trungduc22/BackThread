#import "BTFloatingMediaDock.h"
#import "BTTheme.h"

@implementation BTFloatingMediaDock {
    UIView *_backdropView;
    UIView *_pillView;
    UIView *_cardView;

    UIButton *_pillToggleBtn;
    UIButton *_pillPlayBtn;
    UIButton *_pillCloseBtn;

    UILabel *_titleLabel;
    UILabel *_artistLabel;
    UIButton *_prevBtn;
    UIButton *_playBtn;
    UIButton *_nextBtn;
    UIButton *_muteBtn;
    UISlider *_volumeSlider;
    UIButton *_pinBtn;
    UIButton *_mediaBtn;
    UIButton *_closeBtn;

    NSLayoutConstraint *_pillWidthConstraint;
    NSLayoutConstraint *_pillHeightConstraint;
    NSLayoutConstraint *_cardWidthConstraint;
    NSLayoutConstraint *_topConstraint;
    NSLayoutConstraint *_trailingConstraint;

    BOOL _isMuted;
    float _volume;
    float _lastNonZeroVolume;
}

- (instancetype)initWithFrame:(CGRect)frame {
    self = [super initWithFrame:frame];
    if (self) {
        _volume = 1.0f;
        _lastNonZeroVolume = 1.0f;
        self.translatesAutoresizingMaskIntoConstraints = NO;
        self.backgroundColor = [UIColor clearColor];
        self.layer.shadowColor = [UIColor blackColor].CGColor;
        self.layer.shadowOpacity = 0.42f;
        self.layer.shadowRadius = 12.0f;
        self.layer.shadowOffset = CGSizeMake(0.0, 4.0);

        _backdropView = [BTTheme nativeBlurBackgroundWithCornerRadius:18.0 darker:YES];
        _backdropView.translatesAutoresizingMaskIntoConstraints = NO;
        _backdropView.layer.borderWidth = 1.0f;
        _backdropView.layer.borderColor = [UIColor colorWithWhite:1.0 alpha:0.16].CGColor;
        [self addSubview:_backdropView];
        [NSLayoutConstraint activateConstraints:@[
            [_backdropView.leadingAnchor constraintEqualToAnchor:self.leadingAnchor],
            [_backdropView.trailingAnchor constraintEqualToAnchor:self.trailingAnchor],
            [_backdropView.topAnchor constraintEqualToAnchor:self.topAnchor],
            [_backdropView.bottomAnchor constraintEqualToAnchor:self.bottomAnchor]
        ]];

        [self buildPillView];
        [self buildCardView];

        UIPanGestureRecognizer *pan = [[UIPanGestureRecognizer alloc] initWithTarget:self action:@selector(handlePan:)];
        [self addGestureRecognizer:pan];

        [self applyExpandedState:NO];
    }
    return self;
}

- (void)buildPillView {
    _pillView = [UIView new];
    _pillView.translatesAutoresizingMaskIntoConstraints = NO;
    [self addSubview:_pillView];

    _pillToggleBtn = [UIButton buttonWithType:UIButtonTypeSystem];
    [_pillToggleBtn setImage:[BTTheme glyphNamed:@"music" size:15.0] forState:UIControlStateNormal];
    [_pillToggleBtn setTintColor:[BTTheme accentTeal]];
    [_pillToggleBtn addTarget:self action:@selector(toggleExpandedTapped) forControlEvents:UIControlEventTouchUpInside];

    _pillPlayBtn = [UIButton buttonWithType:UIButtonTypeSystem];
    [_pillPlayBtn setImage:[BTTheme glyphNamed:@"play" size:15.0] forState:UIControlStateNormal];
    [_pillPlayBtn setTintColor:[UIColor whiteColor]];
    [_pillPlayBtn addTarget:self action:@selector(playPauseTapped) forControlEvents:UIControlEventTouchUpInside];

    _pillCloseBtn = [UIButton buttonWithType:UIButtonTypeSystem];
    [_pillCloseBtn setImage:[BTTheme glyphNamed:@"close" size:13.0] forState:UIControlStateNormal];
    [_pillCloseBtn setTintColor:[UIColor colorWithWhite:1.0 alpha:0.80]];
    [_pillCloseBtn addTarget:self action:@selector(dismissOverlayTapped) forControlEvents:UIControlEventTouchUpInside];

    UIView *sep1 = [UIView new];
    sep1.backgroundColor = [UIColor colorWithWhite:1.0 alpha:0.16];
    sep1.translatesAutoresizingMaskIntoConstraints = NO;

    UIView *sep2 = [UIView new];
    sep2.backgroundColor = [UIColor colorWithWhite:1.0 alpha:0.16];
    sep2.translatesAutoresizingMaskIntoConstraints = NO;

    for (UIButton *b in @[_pillToggleBtn, _pillPlayBtn, _pillCloseBtn]) {
        b.translatesAutoresizingMaskIntoConstraints = NO;
        [_pillView addSubview:b];
    }
    [_pillView addSubview:sep1];
    [_pillView addSubview:sep2];

    _pillWidthConstraint = [self.widthAnchor constraintEqualToConstant:118.0];
    _pillHeightConstraint = [self.heightAnchor constraintEqualToConstant:36.0];

    [NSLayoutConstraint activateConstraints:@[
        [_pillView.leadingAnchor constraintEqualToAnchor:self.leadingAnchor],
        [_pillView.trailingAnchor constraintEqualToAnchor:self.trailingAnchor],
        [_pillView.topAnchor constraintEqualToAnchor:self.topAnchor],
        [_pillView.bottomAnchor constraintEqualToAnchor:self.bottomAnchor],

        [_pillToggleBtn.leadingAnchor constraintEqualToAnchor:_pillView.leadingAnchor constant:2],
        [_pillToggleBtn.topAnchor constraintEqualToAnchor:_pillView.topAnchor],
        [_pillToggleBtn.bottomAnchor constraintEqualToAnchor:_pillView.bottomAnchor],
        [_pillToggleBtn.widthAnchor constraintEqualToConstant:38],

        [sep1.leadingAnchor constraintEqualToAnchor:_pillToggleBtn.trailingAnchor],
        [sep1.centerYAnchor constraintEqualToAnchor:_pillView.centerYAnchor],
        [sep1.widthAnchor constraintEqualToConstant:1],
        [sep1.heightAnchor constraintEqualToConstant:16],

        [_pillPlayBtn.leadingAnchor constraintEqualToAnchor:sep1.trailingAnchor],
        [_pillPlayBtn.topAnchor constraintEqualToAnchor:_pillView.topAnchor],
        [_pillPlayBtn.bottomAnchor constraintEqualToAnchor:_pillView.bottomAnchor],
        [_pillPlayBtn.widthAnchor constraintEqualToConstant:38],

        [sep2.leadingAnchor constraintEqualToAnchor:_pillPlayBtn.trailingAnchor],
        [sep2.centerYAnchor constraintEqualToAnchor:_pillView.centerYAnchor],
        [sep2.widthAnchor constraintEqualToConstant:1],
        [sep2.heightAnchor constraintEqualToConstant:16],

        [_pillCloseBtn.leadingAnchor constraintEqualToAnchor:sep2.trailingAnchor],
        [_pillCloseBtn.trailingAnchor constraintEqualToAnchor:_pillView.trailingAnchor constant:-2],
        [_pillCloseBtn.topAnchor constraintEqualToAnchor:_pillView.topAnchor],
        [_pillCloseBtn.bottomAnchor constraintEqualToAnchor:_pillView.bottomAnchor]
    ]];
}

- (void)buildCardView {
    _cardView = [UIView new];
    _cardView.translatesAutoresizingMaskIntoConstraints = NO;
    [self addSubview:_cardView];

    UIStackView *root = [UIStackView new];
    root.axis = UILayoutConstraintAxisVertical;
    root.spacing = 8.0;
    root.translatesAutoresizingMaskIntoConstraints = NO;
    [_cardView addSubview:root];

    UIStackView *topRow = [UIStackView new];
    topRow.axis = UILayoutConstraintAxisHorizontal;
    topRow.alignment = UIStackViewAlignmentCenter;
    topRow.spacing = 6.0;

    UIButton *collapseBtn = [UIButton buttonWithType:UIButtonTypeSystem];
    [collapseBtn setImage:[BTTheme glyphNamed:@"music" size:14.0] forState:UIControlStateNormal];
    [collapseBtn setTitle:@" Thu gọn" forState:UIControlStateNormal];
    [collapseBtn setTintColor:[BTTheme accentTeal]];
    collapseBtn.titleLabel.font = [UIFont systemFontOfSize:12.0 weight:UIFontWeightSemibold];
    [collapseBtn addTarget:self action:@selector(collapseTapped) forControlEvents:UIControlEventTouchUpInside];

    UIView *spacer = [UIView new];
    [spacer setContentHuggingPriority:UILayoutPriorityDefaultLow forAxis:UILayoutConstraintAxisHorizontal];

    UIButton *cardCloseBtn = [UIButton buttonWithType:UIButtonTypeSystem];
    [cardCloseBtn setImage:[BTTheme glyphNamed:@"close" size:13.0] forState:UIControlStateNormal];
    [cardCloseBtn setTintColor:[UIColor colorWithWhite:1.0 alpha:0.82]];
    [cardCloseBtn addTarget:self action:@selector(dismissOverlayTapped) forControlEvents:UIControlEventTouchUpInside];

    [topRow addArrangedSubview:collapseBtn];
    [topRow addArrangedSubview:spacer];
    [topRow addArrangedSubview:cardCloseBtn];
    [root addArrangedSubview:topRow];

    _titleLabel = [BTTheme labelWithSize:13.5 weight:UIFontWeightBold color:[UIColor whiteColor]];
    _titleLabel.text = @"BackThread Media";
    _titleLabel.lineBreakMode = NSLineBreakByTruncatingTail;
    [root addArrangedSubview:_titleLabel];

    _artistLabel = [BTTheme labelWithSize:11.5 weight:UIFontWeightRegular color:[UIColor colorWithWhite:1.0 alpha:0.68]];
    _artistLabel.text = @"Đang kết nối";
    _artistLabel.lineBreakMode = NSLineBreakByTruncatingTail;
    [root addArrangedSubview:_artistLabel];

    UIStackView *transport = [UIStackView new];
    transport.axis = UILayoutConstraintAxisHorizontal;
    transport.distribution = UIStackViewDistributionFillEqually;
    transport.spacing = 8.0;

    _prevBtn = [UIButton buttonWithType:UIButtonTypeSystem];
    [_prevBtn setImage:[BTTheme glyphNamed:@"previous" size:16.0] forState:UIControlStateNormal];
    [_prevBtn setTintColor:[UIColor whiteColor]];
    _prevBtn.backgroundColor = [UIColor colorWithWhite:1.0 alpha:0.10];
    _prevBtn.layer.cornerRadius = 9.0;
    [_prevBtn addTarget:self action:@selector(prevTapped) forControlEvents:UIControlEventTouchUpInside];

    _playBtn = [UIButton buttonWithType:UIButtonTypeSystem];
    [_playBtn setImage:[BTTheme glyphNamed:@"play" size:17.0] forState:UIControlStateNormal];
    [_playBtn setTintColor:[UIColor blackColor]];
    _playBtn.backgroundColor = [UIColor whiteColor];
    _playBtn.layer.cornerRadius = 9.0;
    [_playBtn addTarget:self action:@selector(playPauseTapped) forControlEvents:UIControlEventTouchUpInside];

    _nextBtn = [UIButton buttonWithType:UIButtonTypeSystem];
    [_nextBtn setImage:[BTTheme glyphNamed:@"next" size:16.0] forState:UIControlStateNormal];
    [_nextBtn setTintColor:[UIColor whiteColor]];
    _nextBtn.backgroundColor = [UIColor colorWithWhite:1.0 alpha:0.10];
    _nextBtn.layer.cornerRadius = 9.0;
    [_nextBtn addTarget:self action:@selector(nextTapped) forControlEvents:UIControlEventTouchUpInside];

    for (UIButton *b in @[_prevBtn, _playBtn, _nextBtn]) {
        [b.heightAnchor constraintEqualToConstant:32.0].active = YES;
        [transport addArrangedSubview:b];
    }
    [root addArrangedSubview:transport];

    UIStackView *volRow = [UIStackView new];
    volRow.axis = UILayoutConstraintAxisHorizontal;
    volRow.alignment = UIStackViewAlignmentCenter;
    volRow.spacing = 6.0;

    _muteBtn = [UIButton buttonWithType:UIButtonTypeSystem];
    [_muteBtn setTitle:@"Vol" forState:UIControlStateNormal];
    [_muteBtn setTitleColor:[UIColor colorWithWhite:1.0 alpha:0.85] forState:UIControlStateNormal];
    _muteBtn.titleLabel.font = [UIFont systemFontOfSize:11.0 weight:UIFontWeightSemibold];
    _muteBtn.backgroundColor = [UIColor colorWithWhite:1.0 alpha:0.10];
    _muteBtn.layer.cornerRadius = 6.0;
    [_muteBtn.widthAnchor constraintEqualToConstant:36.0].active = YES;
    [_muteBtn.heightAnchor constraintEqualToConstant:24.0].active = YES;
    [_muteBtn addTarget:self action:@selector(muteToggleTapped) forControlEvents:UIControlEventTouchUpInside];

    _volumeSlider = [UISlider new];
    _volumeSlider.minimumValue = 0.0f;
    _volumeSlider.maximumValue = 1.0f;
    _volumeSlider.value = 1.0f;
    _volumeSlider.minimumTrackTintColor = [BTTheme accentTeal];
    [_volumeSlider addTarget:self action:@selector(volumeSliderChanged:) forControlEvents:UIControlEventValueChanged];

    [volRow addArrangedSubview:_muteBtn];
    [volRow addArrangedSubview:_volumeSlider];
    [root addArrangedSubview:volRow];

    UIStackView *actions = [UIStackView new];
    actions.axis = UILayoutConstraintAxisHorizontal;
    actions.spacing = 6.0;
    actions.distribution = UIStackViewDistributionFillEqually;

    _pinBtn = [UIButton buttonWithType:UIButtonTypeSystem];
    [_pinBtn setTitle:@"📌 Ghim" forState:UIControlStateNormal];
    [_pinBtn setTitleColor:[UIColor colorWithWhite:1.0 alpha:0.90] forState:UIControlStateNormal];
    _pinBtn.backgroundColor = [UIColor colorWithWhite:1.0 alpha:0.12];
    _pinBtn.titleLabel.font = [UIFont systemFontOfSize:11.0 weight:UIFontWeightSemibold];
    _pinBtn.layer.cornerRadius = 8.0;
    [_pinBtn.heightAnchor constraintEqualToConstant:30.0].active = YES;
    [_pinBtn addTarget:self action:@selector(pinToggleTapped) forControlEvents:UIControlEventTouchUpInside];

    _mediaBtn = [UIButton buttonWithType:UIButtonTypeSystem];
    [_mediaBtn setTitle:@"Về Media" forState:UIControlStateNormal];
    [_mediaBtn setTitleColor:[BTTheme accentTeal] forState:UIControlStateNormal];
    _mediaBtn.backgroundColor = [[BTTheme accentTeal] colorWithAlphaComponent:0.18];
    _mediaBtn.titleLabel.font = [UIFont systemFontOfSize:11.0 weight:UIFontWeightSemibold];
    _mediaBtn.layer.cornerRadius = 8.0;
    [_mediaBtn.heightAnchor constraintEqualToConstant:30.0].active = YES;
    [_mediaBtn addTarget:self action:@selector(openMediaTapped) forControlEvents:UIControlEventTouchUpInside];

    _closeBtn = [UIButton buttonWithType:UIButtonTypeSystem];
    [_closeBtn setTitle:@"Đóng" forState:UIControlStateNormal];
    [_closeBtn setTitleColor:[UIColor colorWithWhite:1.0 alpha:0.90] forState:UIControlStateNormal];
    _closeBtn.backgroundColor = [UIColor colorWithWhite:1.0 alpha:0.12];
    _closeBtn.titleLabel.font = [UIFont systemFontOfSize:11.0 weight:UIFontWeightSemibold];
    _closeBtn.layer.cornerRadius = 8.0;
    [_closeBtn.heightAnchor constraintEqualToConstant:30.0].active = YES;
    [_closeBtn addTarget:self action:@selector(dismissOverlayTapped) forControlEvents:UIControlEventTouchUpInside];

    [actions addArrangedSubview:_pinBtn];
    [actions addArrangedSubview:_mediaBtn];
    [actions addArrangedSubview:_closeBtn];
    [root addArrangedSubview:actions];

    _cardWidthConstraint = [self.widthAnchor constraintEqualToConstant:264.0];

    [NSLayoutConstraint activateConstraints:@[
        [_cardView.leadingAnchor constraintEqualToAnchor:self.leadingAnchor],
        [_cardView.trailingAnchor constraintEqualToAnchor:self.trailingAnchor],
        [_cardView.topAnchor constraintEqualToAnchor:self.topAnchor],
        [_cardView.bottomAnchor constraintEqualToAnchor:self.bottomAnchor],

        [root.leadingAnchor constraintEqualToAnchor:_cardView.leadingAnchor constant:12],
        [root.trailingAnchor constraintEqualToAnchor:_cardView.trailingAnchor constant:-12],
        [root.topAnchor constraintEqualToAnchor:_cardView.topAnchor constant:10],
        [root.bottomAnchor constraintEqualToAnchor:_cardView.bottomAnchor constant:-10]
    ]];
}

- (void)installInSuperview:(UIView *)superview {
    [self removeFromSuperview];
    [superview addSubview:self];
    UILayoutGuide *safe = superview.safeAreaLayoutGuide;
    _topConstraint = [self.topAnchor constraintEqualToAnchor:safe.topAnchor constant:8.0];
    _trailingConstraint = [self.trailingAnchor constraintEqualToAnchor:safe.trailingAnchor constant:-12.0];
    [NSLayoutConstraint activateConstraints:@[
        _topConstraint,
        _trailingConstraint,
        [self.leadingAnchor constraintGreaterThanOrEqualToAnchor:safe.leadingAnchor constant:8.0],
        [self.bottomAnchor constraintLessThanOrEqualToAnchor:safe.bottomAnchor constant:-8.0]
    ]];
}

- (void)setExpanded:(BOOL)expanded animated:(BOOL)animated {
    void (^apply)(void) = ^{
        [self applyExpandedState:expanded];
        [self clampPositionToSuperview];
        [self.superview layoutIfNeeded];
    };
    if (animated) {
        [UIView animateWithDuration:0.20 delay:0 options:UIViewAnimationOptionCurveEaseInOut animations:apply completion:nil];
    } else {
        apply();
    }
}

- (void)applyExpandedState:(BOOL)expanded {
    _expanded = expanded;
    _pillView.hidden = expanded;
    _cardView.hidden = !expanded;
    _pillWidthConstraint.active = !expanded;
    _pillHeightConstraint.active = !expanded;
    _cardWidthConstraint.active = expanded;
    _backdropView.layer.cornerRadius = expanded ? 14.0f : 18.0f;
}

- (void)clampPositionToSuperview {
    if (!self.superview || !_topConstraint || !_trailingConstraint) return;
    CGRect safeFrame = self.superview.safeAreaLayoutGuide.layoutFrame;
    if (safeFrame.size.width < 100.0 || safeFrame.size.height < 100.0) return;

    CGFloat w = _expanded ? 264.0f : 118.0f;
    CGFloat h = _expanded ? 196.0f : 36.0f;
    CGFloat minTrailing = -(safeFrame.size.width - w - 8.0f);
    _trailingConstraint.constant = MAX(minTrailing, MIN(-8.0f, _trailingConstraint.constant));
    _topConstraint.constant = MAX(6.0f, MIN(safeFrame.size.height - h - 8.0f, _topConstraint.constant));
}

- (void)handlePan:(UIPanGestureRecognizer *)gr {
    if (!self.superview || !_topConstraint || !_trailingConstraint) return;
    if (gr.state == UIGestureRecognizerStateChanged) {
        CGPoint delta = [gr translationInView:self.superview];
        [gr setTranslation:CGPointZero inView:self.superview];
        _trailingConstraint.constant += delta.x;
        _topConstraint.constant += delta.y;
        [self clampPositionToSuperview];
    }
}

- (void)updateTitle:(NSString *)title artist:(NSString *)artist playing:(BOOL)playing volume:(float)volume {
    _volume = MAX(0.0f, MIN(1.0f, volume));
    if (_volume > 0.01f) {
        _lastNonZeroVolume = _volume;
        _isMuted = NO;
    } else {
        _isMuted = YES;
    }

    _titleLabel.text = title.length ? title : @"BackThread Media";
    _artistLabel.text = artist.length ? artist : @"PC đang kết nối";
    UIImage *playImg = [BTTheme glyphNamed:(playing ? @"pause" : @"play") size:16.0];
    [_pillPlayBtn setImage:playImg forState:UIControlStateNormal];
    [_playBtn setImage:playImg forState:UIControlStateNormal];

    if (!_volumeSlider.tracking) {
        _volumeSlider.value = _volume;
    }
    [_muteBtn setTitle:(_isMuted ? @"Mute" : @"Vol") forState:UIControlStateNormal];
    [_muteBtn setTitleColor:(_isMuted ? [BTTheme accentRed] : [UIColor colorWithWhite:1.0 alpha:0.85]) forState:UIControlStateNormal];
}

- (void)toggleExpandedTapped {
    [self setExpanded:!_expanded animated:YES];
}

- (void)collapseTapped {
    [self setExpanded:NO animated:YES];
}

- (void)playPauseTapped {
    if (self.onPlayPauseTapped) self.onPlayPauseTapped();
}

- (void)prevTapped {
    if (self.onPreviousTapped) self.onPreviousTapped();
}

- (void)nextTapped {
    if (self.onNextTapped) self.onNextTapped();
}

- (void)muteToggleTapped {
    float next = _isMuted ? MAX(0.25f, _lastNonZeroVolume) : 0.0f;
    _isMuted = (next <= 0.001f);
    _volume = next;
    _volumeSlider.value = next;
    [_muteBtn setTitle:(_isMuted ? @"Mute" : @"Vol") forState:UIControlStateNormal];
    [_muteBtn setTitleColor:(_isMuted ? [BTTheme accentRed] : [UIColor colorWithWhite:1.0 alpha:0.85]) forState:UIControlStateNormal];
    if (self.onVolumeChanged) self.onVolumeChanged(next);
}

- (void)volumeSliderChanged:(UISlider *)sender {
    _volume = sender.value;
    _isMuted = (_volume <= 0.001f);
    if (!_isMuted) _lastNonZeroVolume = _volume;
    [_muteBtn setTitle:(_isMuted ? @"Mute" : @"Vol") forState:UIControlStateNormal];
    [_muteBtn setTitleColor:(_isMuted ? [BTTheme accentRed] : [UIColor colorWithWhite:1.0 alpha:0.85]) forState:UIControlStateNormal];
    if (self.onVolumeChanged) self.onVolumeChanged(_volume);
}

- (void)openMediaTapped {
    [self setExpanded:NO animated:NO];
    if (self.onOpenMediaVideoTapped) self.onOpenMediaVideoTapped();
}

- (void)dismissOverlayTapped {
    [self setExpanded:NO animated:NO];
    if (self.onDismissOverlayTapped) self.onDismissOverlayTapped();
}

- (void)pinToggleTapped {
    if (self.onPinToggleTapped) self.onPinToggleTapped();
}

- (void)setPinned:(BOOL)pinned {
    dispatch_async(dispatch_get_main_queue(), ^{
        if (!self->_pinBtn) return;
        [self->_pinBtn setTitle:(pinned ? @"📌 Đã ghim" : @"📌 Ghim") forState:UIControlStateNormal];
        if (pinned) {
            [self->_pinBtn setTitleColor:[UIColor blackColor] forState:UIControlStateNormal];
            self->_pinBtn.backgroundColor = [BTTheme accentTeal];
        } else {
            [self->_pinBtn setTitleColor:[UIColor colorWithWhite:1.0 alpha:0.90] forState:UIControlStateNormal];
            self->_pinBtn.backgroundColor = [UIColor colorWithWhite:1.0 alpha:0.12];
        }
    });
}

@end
