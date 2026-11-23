#import "BTNavigationDrawerView.h"
#import "BTTheme.h"

@implementation BTNavigationDrawerView {
    UIControl *_backdrop;
    UIView *_panelView;
    UIScrollView *_scrollView;
    UIStackView *_contentStack;

    UIView *_statusDot;
    UILabel *_connectionLabel;
    NSArray<UIButton *> *_navButtons;

    UIButton *_focusButton;
    UIButton *_qualityButton;
    UIButton *_awakeButton;

    UIScreenEdgePanGestureRecognizer *_edgePan;
    UIPanGestureRecognizer *_closePan;
    UIViewPropertyAnimator *_animator;

    BTNavigationDrawerState _drawerState;
    NSUInteger _transitionGeneration;
    CGFloat _dragStartProgress;
    NSInteger _activeTag;
}

- (instancetype)initWithFrame:(CGRect)frame {
    if ((self = [super initWithFrame:frame])) {
        self.hidden = YES;
        self.backgroundColor = [UIColor clearColor];
        _drawerState = BTNavigationDrawerStateClosed;
        _activeTag = 1;

        _backdrop = [UIControl new];
        _backdrop.backgroundColor = [UIColor colorWithWhite:0.0 alpha:0.46];
        _backdrop.alpha = 0.0;
        _backdrop.accessibilityLabel = @"Dismiss menu";
        [_backdrop addTarget:self action:@selector(backdropTapped) forControlEvents:UIControlEventTouchUpInside];
        [self addSubview:_backdrop];

        _panelView = [UIView new];
        _panelView.backgroundColor = [UIColor clearColor];
        _panelView.layer.shadowColor = [UIColor blackColor].CGColor;
        _panelView.layer.shadowOpacity = 0.25f;
        _panelView.layer.shadowRadius = 18.0;
        _panelView.layer.shadowOffset = CGSizeMake(-4.0, 0.0);
        [self addSubview:_panelView];

        UIView *drawerBlur = [BTTheme nativeBlurBackgroundWithCornerRadius:0.0 darker:YES];
        drawerBlur.translatesAutoresizingMaskIntoConstraints = NO;
        [_panelView addSubview:drawerBlur];
        [NSLayoutConstraint activateConstraints:@[
            [drawerBlur.leadingAnchor constraintEqualToAnchor:_panelView.leadingAnchor],
            [drawerBlur.trailingAnchor constraintEqualToAnchor:_panelView.trailingAnchor],
            [drawerBlur.topAnchor constraintEqualToAnchor:_panelView.topAnchor],
            [drawerBlur.bottomAnchor constraintEqualToAnchor:_panelView.bottomAnchor]
        ]];

        _closePan = [[UIPanGestureRecognizer alloc] initWithTarget:self action:@selector(handleClosePan:)];
        _closePan.delegate = self;
        [_panelView addGestureRecognizer:_closePan];

        _scrollView = [UIScrollView new];
        _scrollView.alwaysBounceVertical = YES;
        _scrollView.showsVerticalScrollIndicator = YES;
        _scrollView.translatesAutoresizingMaskIntoConstraints = NO;
        [_panelView addSubview:_scrollView];

        _contentStack = [UIStackView new];
        _contentStack.axis = UILayoutConstraintAxisVertical;
        _contentStack.spacing = 6.0;
        _contentStack.translatesAutoresizingMaskIntoConstraints = NO;
        [_scrollView addSubview:_contentStack];

        [NSLayoutConstraint activateConstraints:@[
            [_scrollView.topAnchor constraintEqualToAnchor:_panelView.safeAreaLayoutGuide.topAnchor],
            [_scrollView.bottomAnchor constraintEqualToAnchor:_panelView.safeAreaLayoutGuide.bottomAnchor],
            [_scrollView.leadingAnchor constraintEqualToAnchor:_panelView.leadingAnchor],
            [_scrollView.trailingAnchor constraintEqualToAnchor:_panelView.safeAreaLayoutGuide.trailingAnchor],

            [_contentStack.topAnchor constraintEqualToAnchor:_scrollView.contentLayoutGuide.topAnchor constant:12.0],
            [_contentStack.bottomAnchor constraintEqualToAnchor:_scrollView.contentLayoutGuide.bottomAnchor constant:-20.0],
            [_contentStack.leadingAnchor constraintEqualToAnchor:_scrollView.contentLayoutGuide.leadingAnchor constant:14.0],
            [_contentStack.trailingAnchor constraintEqualToAnchor:_scrollView.contentLayoutGuide.trailingAnchor constant:-14.0],
            [_contentStack.widthAnchor constraintEqualToAnchor:_scrollView.frameLayoutGuide.widthAnchor constant:-28.0]
        ]];

        [self buildDrawerContent];
    }
    return self;
}

- (void)buildDrawerContent {
    /* Header row: connection status + close button */
    UIView *header = [UIView new];
    header.translatesAutoresizingMaskIntoConstraints = NO;

    _statusDot = [UIView new];
    _statusDot.backgroundColor = [BTTheme accentAmber];
    _statusDot.layer.cornerRadius = 4.0;
    _statusDot.translatesAutoresizingMaskIntoConstraints = NO;
    [header addSubview:_statusDot];

    _connectionLabel = [UILabel new];
    _connectionLabel.font = [BTTheme dynamicFontForTextStyle:UIFontTextStyleFootnote weight:UIFontWeightSemibold maxPointSize:16.0];
    _connectionLabel.textColor = [BTTheme textSecondary];
    _connectionLabel.text = @"Not Connected";
    _connectionLabel.numberOfLines = 1;
    _connectionLabel.lineBreakMode = NSLineBreakByTruncatingTail;
    _connectionLabel.translatesAutoresizingMaskIntoConstraints = NO;
    [header addSubview:_connectionLabel];

    UIButton *closeBtn = [UIButton buttonWithType:UIButtonTypeSystem];
    [closeBtn setImage:[BTTheme glyphNamed:@"close" size:15.0] forState:UIControlStateNormal];
    closeBtn.tintColor = [BTTheme textSecondary];
    closeBtn.accessibilityLabel = @"Close menu";
    closeBtn.translatesAutoresizingMaskIntoConstraints = NO;
    [closeBtn addTarget:self action:@selector(backdropTapped) forControlEvents:UIControlEventTouchUpInside];
    [header addSubview:closeBtn];

    [NSLayoutConstraint activateConstraints:@[
        [header.heightAnchor constraintGreaterThanOrEqualToConstant:44.0],
        [_statusDot.leadingAnchor constraintEqualToAnchor:header.leadingAnchor constant:4.0],
        [_statusDot.centerYAnchor constraintEqualToAnchor:header.centerYAnchor],
        [_statusDot.widthAnchor constraintEqualToConstant:8.0],
        [_statusDot.heightAnchor constraintEqualToConstant:8.0],
        [_connectionLabel.leadingAnchor constraintEqualToAnchor:_statusDot.trailingAnchor constant:8.0],
        [_connectionLabel.centerYAnchor constraintEqualToAnchor:header.centerYAnchor],
        [_connectionLabel.trailingAnchor constraintLessThanOrEqualToAnchor:closeBtn.leadingAnchor constant:-8.0],
        [closeBtn.trailingAnchor constraintEqualToAnchor:header.trailingAnchor],
        [closeBtn.centerYAnchor constraintEqualToAnchor:header.centerYAnchor],
        [closeBtn.widthAnchor constraintEqualToConstant:44.0],
        [closeBtn.heightAnchor constraintEqualToConstant:44.0]
    ]];
    [_contentStack addArrangedSubview:header];

    [_contentStack addArrangedSubview:[self separatorView]];

    /* Primary destinations */
    NSArray<NSDictionary *> *items = @[
        @{@"tag": @1, @"icon": @"music", @"title": @"Now Playing"},
        @{@"tag": @3, @"icon": @"actions", @"title": @"Quick Actions"},
        @{@"tag": @4, @"icon": @"worker", @"title": @"Worker & Audio"},
        @{@"tag": @5, @"icon": @"bell", @"title": @"Notifications"},
        @{@"tag": @6, @"icon": @"settings", @"title": @"Settings & Pairing"}
    ];

    NSMutableArray<UIButton *> *buttons = [NSMutableArray new];
    for (NSDictionary *item in items) {
        UIButton *btn = [UIButton buttonWithType:UIButtonTypeSystem];
        btn.tag = [item[@"tag"] integerValue];
        [btn setImage:[BTTheme glyphNamed:item[@"icon"] size:18.0] forState:UIControlStateNormal];
        [btn setTitle:[NSString stringWithFormat:@"  %@", item[@"title"]] forState:UIControlStateNormal];
        btn.titleLabel.font = [BTTheme dynamicFontForTextStyle:UIFontTextStyleBody weight:UIFontWeightMedium maxPointSize:19.0];
        btn.contentHorizontalAlignment = UIControlContentHorizontalAlignmentLeft;
        btn.tintColor = [BTTheme textPrimary];
        [btn setTitleColor:[BTTheme textPrimary] forState:UIControlStateNormal];
        btn.layer.cornerRadius = 10.0;
#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Wdeprecated-declarations"
        btn.contentEdgeInsets = UIEdgeInsetsMake(10.0, 12.0, 10.0, 12.0);
#pragma clang diagnostic pop
        [btn.heightAnchor constraintGreaterThanOrEqualToConstant:44.0].active = YES;
        [btn addTarget:self action:@selector(destinationTapped:) forControlEvents:UIControlEventTouchUpInside];
        [_contentStack addArrangedSubview:btn];
        [buttons addObject:btn];
    }
    _navButtons = [buttons copy];

    [_contentStack addArrangedSubview:[self separatorView]];

    UILabel *prefsHeader = [UILabel new];
    prefsHeader.font = [BTTheme dynamicFontForTextStyle:UIFontTextStyleCaption1 weight:UIFontWeightSemibold maxPointSize:14.0];
    prefsHeader.textColor = [BTTheme textMuted];
    prefsHeader.text = @"PLAYBACK OPTIONS";
    [_contentStack addArrangedSubview:prefsHeader];

    _focusButton = [self optionRowButtonWithTitle:@"Audio Focus: Auto" action:@selector(focusTapped)];
    _qualityButton = [self optionRowButtonWithTitle:@"Video Quality: Auto" action:@selector(qualityTapped)];
    _awakeButton = [self optionRowButtonWithTitle:@"Keep Screen Awake: On" action:@selector(awakeTapped)];
    [_contentStack addArrangedSubview:_focusButton];
    [_contentStack addArrangedSubview:_qualityButton];
    [_contentStack addArrangedSubview:_awakeButton];

    [self setActiveDestinationTag:_activeTag];
}

- (UIView *)separatorView {
    UIView *line = [UIView new];
    line.backgroundColor = [BTTheme hairlineColor];
    [line.heightAnchor constraintEqualToConstant:1.0 / UIScreen.mainScreen.scale].active = YES;
    return line;
}

- (UIButton *)optionRowButtonWithTitle:(NSString *)title action:(SEL)action {
    UIButton *btn = [UIButton buttonWithType:UIButtonTypeSystem];
    [btn setTitle:title forState:UIControlStateNormal];
    btn.titleLabel.font = [BTTheme dynamicFontForTextStyle:UIFontTextStyleSubheadline weight:UIFontWeightRegular maxPointSize:17.0];
    btn.contentHorizontalAlignment = UIControlContentHorizontalAlignmentLeft;
    [btn setTitleColor:[BTTheme textPrimary] forState:UIControlStateNormal];
    btn.backgroundColor = [BTTheme pillColor];
    btn.layer.cornerRadius = 8.0;
#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Wdeprecated-declarations"
    btn.contentEdgeInsets = UIEdgeInsetsMake(10.0, 12.0, 10.0, 12.0);
#pragma clang diagnostic pop
    [btn.heightAnchor constraintGreaterThanOrEqualToConstant:44.0].active = YES;
    [btn addTarget:self action:action forControlEvents:UIControlEventTouchUpInside];
    return btn;
}

#pragma mark - Hit testing & layout

- (UIView *)hitTest:(CGPoint)point withEvent:(UIEvent *)event {
    if (self.hidden || _drawerState == BTNavigationDrawerStateClosed) {
        return nil;
    }
    return [super hitTest:point withEvent:event];
}

- (CGFloat)panelWidth {
    CGFloat w = self.bounds.size.width;
    if (w <= 0) return 280.0;
    return MIN(300.0, MAX(252.0, w * 0.78));
}

- (void)applyProgress:(CGFloat)progress {
    CGFloat clamped = MAX(0.0, MIN(1.0, progress));
    CGFloat pw = [self panelWidth];
    CGFloat w = self.bounds.size.width;
    CGFloat h = self.bounds.size.height;
    _backdrop.frame = self.bounds;
    _backdrop.alpha = clamped;
    CGFloat closedX = w;
    CGFloat openX = w - pw;
    CGFloat x = closedX + (openX - closedX) * clamped;
    _panelView.frame = CGRectMake(x, 0.0, pw, h);
}

- (void)layoutSubviews {
    [super layoutSubviews];
    if (_drawerState == BTNavigationDrawerStateDragging || _drawerState == BTNavigationDrawerStateAnimating) {
        _backdrop.frame = self.bounds;
        return;
    }
    [self applyProgress:(_drawerState == BTNavigationDrawerStateOpen) ? 1.0 : 0.0];
}

#pragma mark - Public API

- (BTNavigationDrawerState)drawerState {
    return _drawerState;
}

- (BOOL)isOpen {
    return _drawerState == BTNavigationDrawerStateOpen;
}

- (void)attachRightEdgePanToView:(UIView *)hostView {
    if (_edgePan && _edgePan.view) {
        [_edgePan.view removeGestureRecognizer:_edgePan];
    }
    _edgePan = [[UIScreenEdgePanGestureRecognizer alloc] initWithTarget:self action:@selector(handleEdgePan:)];
    _edgePan.edges = UIRectEdgeRight;
    _edgePan.delegate = self;
    [hostView addGestureRecognizer:_edgePan];
}

- (void)toggleAnimated:(BOOL)animated {
    BOOL shouldOpen = (_drawerState == BTNavigationDrawerStateClosed);
    [self setOpen:shouldOpen animated:animated];
}

- (void)cancelInFlightAnimation {
    if (_animator) {
        [_animator stopAnimation:YES];
        _animator = nil;
    }
}

- (void)setOpen:(BOOL)open animated:(BOOL)animated {
    [self cancelInFlightAnimation];
    NSUInteger gen = ++_transitionGeneration;

    if (open) {
        self.hidden = NO;
        [self.superview bringSubviewToFront:self];
        if (_drawerState == BTNavigationDrawerStateClosed) {
            [self applyProgress:0.0];
        }
    }

    CGFloat targetProgress = open ? 1.0 : 0.0;
    NSTimeInterval duration = (animated && !UIAccessibilityIsReduceMotionEnabled()) ? (open ? 0.24 : 0.20) : 0.0;

    if (duration <= 0.0) {
        [self applyProgress:targetProgress];
        self.hidden = !open;
        self.accessibilityViewIsModal = open;
        _drawerState = open ? BTNavigationDrawerStateOpen : BTNavigationDrawerStateClosed;
        if (self.onDrawerStateChanged) self.onDrawerStateChanged(_drawerState);
        return;
    }

    _drawerState = BTNavigationDrawerStateAnimating;
    if (self.onDrawerStateChanged) self.onDrawerStateChanged(_drawerState);

    __weak typeof(self) weakSelf = self;
    _animator = [[UIViewPropertyAnimator alloc] initWithDuration:duration
                                                           curve:open ? UIViewAnimationCurveEaseOut : UIViewAnimationCurveEaseIn
                                                      animations:^{
        [weakSelf applyProgress:targetProgress];
    }];
    [_animator addCompletion:^(UIViewAnimatingPosition finalPosition) {
        (void)finalPosition;
        BTNavigationDrawerView *strong = weakSelf;
        if (!strong || strong->_transitionGeneration != gen) return;
        strong->_animator = nil;
        strong.hidden = !open;
        strong.accessibilityViewIsModal = open;
        strong->_drawerState = open ? BTNavigationDrawerStateOpen : BTNavigationDrawerStateClosed;
        if (strong.onDrawerStateChanged) strong.onDrawerStateChanged(strong->_drawerState);
    }];
    [_animator startAnimation];
}

- (void)setActiveDestinationTag:(NSInteger)tag {
    _activeTag = tag;
    for (UIButton *btn in _navButtons) {
        BOOL selected = (btn.tag == tag);
        btn.backgroundColor = selected ? [[BTTheme systemTintColor] colorWithAlphaComponent:0.15] : [UIColor clearColor];
        btn.tintColor = selected ? [BTTheme systemTintColor] : [BTTheme textPrimary];
        [btn setTitleColor:(selected ? [BTTheme systemTintColor] : [BTTheme textPrimary]) forState:UIControlStateNormal];
    }
}

- (void)setConnectionText:(NSString *)text connected:(BOOL)connected {
    _connectionLabel.text = text.length ? text : (connected ? @"Connected" : @"Not Connected");
    _statusDot.backgroundColor = connected ? [BTTheme accentGreen] : [BTTheme accentAmber];
}

- (void)setFocusPolicy:(NSString *)focusPolicy
            qualityCap:(NSString *)qualityCap
             keepAwake:(BOOL)keepAwake {
    [_focusButton setTitle:[NSString stringWithFormat:@"Audio Focus: %@", focusPolicy.length ? focusPolicy : @"Auto"]
                  forState:UIControlStateNormal];
    [_qualityButton setTitle:[NSString stringWithFormat:@"Video Quality: %@", qualityCap.length ? qualityCap : @"auto"]
                    forState:UIControlStateNormal];
    [_awakeButton setTitle:[NSString stringWithFormat:@"Keep Screen Awake: %@", keepAwake ? @"On" : @"Off"]
                  forState:UIControlStateNormal];
}

#pragma mark - Gestures

- (BOOL)gestureRecognizerShouldBegin:(UIGestureRecognizer *)gestureRecognizer {
    if (gestureRecognizer == _edgePan) {
        return _drawerState == BTNavigationDrawerStateClosed;
    }
    if (gestureRecognizer == _closePan) {
        if (_drawerState != BTNavigationDrawerStateOpen) return NO;
        CGPoint velocity = [_closePan velocityInView:_panelView];
        /* Require clearly horizontal rightward swipe so vertical scrolling never triggers dismissal */
        return fabs(velocity.x) > fabs(velocity.y) && velocity.x > 0;
    }
    return YES;
}

- (void)handleEdgePan:(UIScreenEdgePanGestureRecognizer *)pan {
    CGFloat pw = [self panelWidth];
    CGPoint tx = [pan translationInView:self];
    CGPoint vel = [pan velocityInView:self];

    switch (pan.state) {
        case UIGestureRecognizerStateBegan:
            [self cancelInFlightAnimation];
            _transitionGeneration++;
            self.hidden = NO;
            [self.superview bringSubviewToFront:self];
            _drawerState = BTNavigationDrawerStateDragging;
            _dragStartProgress = 0.0;
            [self applyProgress:0.0];
            break;
        case UIGestureRecognizerStateChanged: {
            CGFloat p = _dragStartProgress + (-tx.x / pw);
            [self applyProgress:p];
            break;
        }
        case UIGestureRecognizerStateEnded:
        case UIGestureRecognizerStateCancelled: {
            CGFloat p = _dragStartProgress + (-tx.x / pw);
            BOOL shouldOpen = (p > 0.32) || (vel.x < -380.0);
            [self setOpen:shouldOpen animated:YES];
            break;
        }
        default:
            break;
    }
}

- (void)handleClosePan:(UIPanGestureRecognizer *)pan {
    CGFloat pw = [self panelWidth];
    CGPoint tx = [pan translationInView:self];
    CGPoint vel = [pan velocityInView:self];

    switch (pan.state) {
        case UIGestureRecognizerStateBegan:
            [self cancelInFlightAnimation];
            _transitionGeneration++;
            _drawerState = BTNavigationDrawerStateDragging;
            _dragStartProgress = 1.0;
            break;
        case UIGestureRecognizerStateChanged: {
            CGFloat p = _dragStartProgress - (tx.x / pw);
            [self applyProgress:p];
            break;
        }
        case UIGestureRecognizerStateEnded:
        case UIGestureRecognizerStateCancelled: {
            CGFloat p = _dragStartProgress - (tx.x / pw);
            BOOL shouldOpen = (p > 0.65) && (vel.x < 350.0);
            [self setOpen:shouldOpen animated:YES];
            break;
        }
        default:
            break;
    }
}

#pragma mark - Actions

- (void)backdropTapped {
    [self setOpen:NO animated:YES];
}

- (void)destinationTapped:(UIButton *)sender {
    [self setOpen:NO animated:YES];
    if (self.onSelectDestination) {
        self.onSelectDestination(sender.tag);
    }
}

- (void)focusTapped {
    if (self.onCycleFocusPolicy) self.onCycleFocusPolicy();
}

- (void)qualityTapped {
    if (self.onCycleQualityCap) self.onCycleQualityCap();
}

- (void)awakeTapped {
    if (self.onToggleKeepAwake) self.onToggleKeepAwake();
}

@end
