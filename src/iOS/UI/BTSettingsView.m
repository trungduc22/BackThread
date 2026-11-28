#import "BTSettingsView.h"
#import "BTTheme.h"

@implementation BTSettingsView {
    UIScrollView *_scroll;
    UILabel *_diagLabel;
    UILabel *_audioLabel;
    UILabel *_cacheFeedbackLabel;
}

- (instancetype)initWithFrame:(CGRect)frame {
    if ((self = [super initWithFrame:frame])) {
        self.backgroundColor = [BTTheme groupedBackgroundColor];
        _scroll = [UIScrollView new];
        _scroll.translatesAutoresizingMaskIntoConstraints = NO;
        [self addSubview:_scroll];

        UIView *pairCard = [BTTheme cardView];
        UILabel *pairTitle = [BTTheme labelWithSize:13 weight:UIFontWeightSemibold color:[BTTheme textSecondary]];
        pairTitle.text = @"PAIRING";
        UILabel *pairHint = [BTTheme labelWithSize:13 weight:UIFontWeightRegular color:[BTTheme textSecondary]];
        pairHint.numberOfLines = 0;
        pairHint.text = @"Scan the QR code in BackThread Settings on Windows, or enter a pairing key manually.";
        UIButton *qrBtn = [BTTheme primaryButtonWithTitle:@"Scan Wi-Fi QR Code" target:self action:@selector(scanQrTapped)];
        UIButton *pairBtn = [BTTheme pillButtonWithTitle:@"Enter Key Manually" target:self action:@selector(pairTapped)];
        UIStackView *pairRow = [[UIStackView alloc] initWithArrangedSubviews:@[qrBtn, pairBtn]];
        pairRow.axis = UILayoutConstraintAxisHorizontal;
        pairRow.spacing = 8;
        pairRow.distribution = UIStackViewDistributionFillEqually;
        UIStackView *pairStack = [[UIStackView alloc] initWithArrangedSubviews:@[pairTitle, pairHint, pairRow]];
        pairStack.axis = UILayoutConstraintAxisVertical;
        pairStack.spacing = 8;
        pairStack.translatesAutoresizingMaskIntoConstraints = NO;
        [pairCard addSubview:pairStack];

        UIView *diagCard = [BTTheme cardView];
        UILabel *diagTitle = [BTTheme labelWithSize:13 weight:UIFontWeightSemibold color:[BTTheme textSecondary]];
        diagTitle.text = @"DIAGNOSTICS & STORAGE";
        _diagLabel = [BTTheme labelWithSize:13 weight:UIFontWeightMedium color:[BTTheme textPrimary]];
        _diagLabel.numberOfLines = 0;
        _diagLabel.text = @"Not connected to host";
        _audioLabel = [BTTheme labelWithSize:12 weight:UIFontWeightRegular color:[BTTheme textSecondary]];
        _audioLabel.numberOfLines = 0;
        _audioLabel.text = @"Audio session idle";
        _cacheFeedbackLabel = [BTTheme labelWithSize:12 weight:UIFontWeightRegular color:[BTTheme textMuted]];
        _cacheFeedbackLabel.text = @"Buffered media cache is automatically bounded to 24 MB.";

        UIButton *evictBtn = [BTTheme pillButtonWithTitle:@"Clear Media Cache" target:self action:@selector(evictTapped)];
        UIButton *clearBtn = [BTTheme pillButtonWithTitle:@"Clear Notifications" target:self action:@selector(clearTapped)];
        UIStackView *btnRow = [[UIStackView alloc] initWithArrangedSubviews:@[evictBtn, clearBtn]];
        btnRow.axis = UILayoutConstraintAxisHorizontal;
        btnRow.spacing = 8;
        btnRow.distribution = UIStackViewDistributionFillEqually;

        UILabel *podLabel = [BTTheme labelWithSize:13 weight:UIFontWeightRegular color:[BTTheme textPrimary]];
        podLabel.text = @"Share motion and tactile triggers with the paired PC";
        UISwitch *pod = [UISwitch new];
        pod.accessibilityLabel = podLabel.text;
        [pod addTarget:self action:@selector(sensorPodChanged:) forControlEvents:UIControlEventValueChanged];
        UIStackView *podRow = [[UIStackView alloc] initWithArrangedSubviews:@[podLabel, pod]];
        podRow.spacing = 8;
        podRow.alignment = UIStackViewAlignmentCenter;
        UILabel *tactile = [BTTheme labelWithSize:13 weight:UIFontWeightSemibold color:[BTTheme textPrimary]];
        tactile.text = @"Double-tap here to send a desk trigger";
        tactile.numberOfLines = 0;
        tactile.userInteractionEnabled = YES;
        UITapGestureRecognizer *quick = [[UITapGestureRecognizer alloc] initWithTarget:self action:@selector(tactileTapped:)];
        quick.numberOfTapsRequired = 2;
        [tactile addGestureRecognizer:quick];
        UIStackView *diagStack = [[UIStackView alloc] initWithArrangedSubviews:@[diagTitle, _diagLabel, _audioLabel, _cacheFeedbackLabel, btnRow, podRow, tactile]];
        diagStack.axis = UILayoutConstraintAxisVertical;
        diagStack.spacing = 8;
        diagStack.translatesAutoresizingMaskIntoConstraints = NO;
        [diagCard addSubview:diagStack];

        UIView *aboutCard = [BTTheme cardView];
        NSString *ver = [NSBundle.mainBundle.infoDictionary objectForKey:@"CFBundleShortVersionString"] ?: @"0.3.0";
        UILabel *aboutTitle = [BTTheme labelWithSize:13 weight:UIFontWeightSemibold color:[BTTheme textSecondary]];
        aboutTitle.text = @"ABOUT";
        UILabel *aboutDetail = [BTTheme labelWithSize:13 weight:UIFontWeightRegular color:[BTTheme textPrimary]];
        aboutDetail.numberOfLines = 0;
#if defined(BT_BUILD_ROOTED) && BT_BUILD_ROOTED
        aboutDetail.text = [NSString stringWithFormat:@"BackThread Companion · Version %@\nBuild Profile: ROOTED (SSH-Only Privileged Modules)", ver];
#else
        aboutDetail.text = [NSString stringWithFormat:@"BackThread Companion · Version %@\nBuild Profile: STOCK (Public iOS APIs Only)", ver];
#endif
        UIStackView *aboutStack = [[UIStackView alloc] initWithArrangedSubviews:@[aboutTitle, aboutDetail]];
        aboutStack.axis = UILayoutConstraintAxisVertical;
        aboutStack.spacing = 4;
        aboutStack.translatesAutoresizingMaskIntoConstraints = NO;
        [aboutCard addSubview:aboutStack];

        NSMutableArray<UIView *> *cards = [NSMutableArray arrayWithObjects:pairCard, diagCard, nil];

#if defined(BT_BUILD_ROOTED) && BT_BUILD_ROOTED
        UIView *rootedCard = [BTTheme cardView];
        UILabel *rootedTitle = [BTTheme labelWithSize:13 weight:UIFontWeightSemibold color:[BTTheme textSecondary]];
        rootedTitle.text = @"ROOTED MODULES (SSH-ONLY)";
        UILabel *rootedDetail = [BTTheme labelWithSize:12 weight:UIFontWeightRegular color:[BTTheme textPrimary]];
        rootedDetail.numberOfLines = 0;
        rootedDetail.text =
            @"SSH Connection: Requires SSH (default user: root)\n"
            @"Rooted Capabilities: Diagnostics · Device Services · Privileged Audio\n"
            @"Security Boundary: Ordinary Wi-Fi pairing does NOT grant SSH access. "
            @"All privileged operations run exclusively from Windows over authenticated SSH with host-key verification. "
            @"Configure SSH credentials on Windows BackThread Settings.";
        UIStackView *rootedStack = [[UIStackView alloc] initWithArrangedSubviews:@[rootedTitle, rootedDetail]];
        rootedStack.axis = UILayoutConstraintAxisVertical;
        rootedStack.spacing = 6;
        rootedStack.translatesAutoresizingMaskIntoConstraints = NO;
        [rootedCard addSubview:rootedStack];
        [NSLayoutConstraint activateConstraints:@[
            [rootedStack.leadingAnchor constraintEqualToAnchor:rootedCard.leadingAnchor constant:14],
            [rootedStack.trailingAnchor constraintEqualToAnchor:rootedCard.trailingAnchor constant:-14],
            [rootedStack.topAnchor constraintEqualToAnchor:rootedCard.topAnchor constant:12],
            [rootedStack.bottomAnchor constraintEqualToAnchor:rootedCard.bottomAnchor constant:-12]
        ]];
        [cards addObject:rootedCard];
#endif

        [cards addObject:aboutCard];
        UIStackView *root = [[UIStackView alloc] initWithArrangedSubviews:cards];
        root.axis = UILayoutConstraintAxisVertical;
        root.spacing = 12;
        root.translatesAutoresizingMaskIntoConstraints = NO;
        [_scroll addSubview:root];

        [NSLayoutConstraint activateConstraints:@[
            [_scroll.leadingAnchor constraintEqualToAnchor:self.leadingAnchor],
            [_scroll.trailingAnchor constraintEqualToAnchor:self.trailingAnchor],
            [_scroll.topAnchor constraintEqualToAnchor:self.topAnchor],
            [_scroll.bottomAnchor constraintEqualToAnchor:self.bottomAnchor],

            [root.leadingAnchor constraintEqualToAnchor:_scroll.contentLayoutGuide.leadingAnchor constant:16],
            [root.trailingAnchor constraintEqualToAnchor:_scroll.contentLayoutGuide.trailingAnchor constant:-16],
            [root.topAnchor constraintEqualToAnchor:_scroll.contentLayoutGuide.topAnchor constant:12],
            [root.bottomAnchor constraintEqualToAnchor:_scroll.contentLayoutGuide.bottomAnchor constant:-16],
            [root.widthAnchor constraintEqualToAnchor:_scroll.frameLayoutGuide.widthAnchor constant:-32],

            [pairStack.leadingAnchor constraintEqualToAnchor:pairCard.leadingAnchor constant:14],
            [pairStack.trailingAnchor constraintEqualToAnchor:pairCard.trailingAnchor constant:-14],
            [pairStack.topAnchor constraintEqualToAnchor:pairCard.topAnchor constant:12],
            [pairStack.bottomAnchor constraintEqualToAnchor:pairCard.bottomAnchor constant:-12],

            [diagStack.leadingAnchor constraintEqualToAnchor:diagCard.leadingAnchor constant:14],
            [diagStack.trailingAnchor constraintEqualToAnchor:diagCard.trailingAnchor constant:-14],
            [diagStack.topAnchor constraintEqualToAnchor:diagCard.topAnchor constant:12],
            [diagStack.bottomAnchor constraintEqualToAnchor:diagCard.bottomAnchor constant:-12],

            [aboutStack.leadingAnchor constraintEqualToAnchor:aboutCard.leadingAnchor constant:14],
            [aboutStack.trailingAnchor constraintEqualToAnchor:aboutCard.trailingAnchor constant:-14],
            [aboutStack.topAnchor constraintEqualToAnchor:aboutCard.topAnchor constant:12],
            [aboutStack.bottomAnchor constraintEqualToAnchor:aboutCard.bottomAnchor constant:-12]
        ]];
    }
    return self;
}

- (void)tactileTapped:(UITapGestureRecognizer *)gesture {
    if (gesture.state == UIGestureRecognizerStateRecognized && self.onTactileTrigger)
        self.onTactileTrigger();
}

- (void)sensorPodChanged:(UISwitch *)sender {
    if (self.onSensorPodChanged) self.onSensorPodChanged(sender.isOn);
}

- (void)pairTapped { if (self.onPairTapped) self.onPairTapped(); }
- (void)scanQrTapped { if (self.onScanQrTapped) self.onScanQrTapped(); }
- (void)evictTapped {
    _cacheFeedbackLabel.text = @"Media cache cleared.";
    if (self.onEvictCacheTapped) self.onEvictCacheTapped();
}
- (void)clearTapped {
    _cacheFeedbackLabel.text = @"Notification history cleared.";
    if (self.onClearHistoryTapped) self.onClearHistoryTapped();
}

- (void)updateDiagnosticsWithConnection:(NSString *)connection
                               pcmStats:(NSDictionary *)pcmStats
                          sessionStatus:(NSDictionary *)sessionStatus {
    NSUInteger buffered = [pcmStats[@"bufferedBytes"] unsignedIntegerValue] / 4;
    NSUInteger capacity = [pcmStats[@"ringCapacityBytes"] unsignedIntegerValue] / 4;
    if (capacity == 0) capacity = 4800;
    NSUInteger drop = [pcmStats[@"droppedBytes"] unsignedIntegerValue];
    NSUInteger sil = [pcmStats[@"silenceBytes"] unsignedIntegerValue];
    _diagLabel.text = [NSString stringWithFormat:@"Host: %@ · PCM Buffer: %lu / %lu fr · Drop %lu B · Gap %lu B",
                       connection.length ? connection : @"Disconnected",
                       (unsigned long)buffered, (unsigned long)capacity, (unsigned long)drop, (unsigned long)sil];

    BOOL pcmActive = [sessionStatus[@"pcmReceiverActive"] boolValue];
    BOOL indActive = [sessionStatus[@"independentMediaActive"] boolValue];
    NSString *focus = [sessionStatus[@"focusPolicy"] isKindOfClass:NSString.class] ? sessionStatus[@"focusPolicy"] : @"Auto";
    float vol = [sessionStatus[@"independentVolume"] floatValue];
    _audioLabel.text = [NSString stringWithFormat:@"AVAudioSession: PCM %@ · Independent AVPlayer %@ · Focus %@ · Vol %.0f%%",
                        pcmActive ? @"Active" : @"Off",
                        indActive ? @"Active" : @"Idle",
                        focus,
                        vol * 100.0f];
}

@end
