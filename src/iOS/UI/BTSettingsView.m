#import "BTSettingsView.h"
#import "BTTheme.h"

@implementation BTSettingsView {
    UIScrollView *_scroll;
    UILabel *_diagLabel;
    UILabel *_audioLabel;
    UILabel *_cacheFeedbackLabel;
    UIButton *_focusButton;
    UIButton *_qualityButton;
    UIButton *_awakeButton;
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
        pairHint.text = @"Scan the QR code in BackThread on Windows, or enter a pairing key manually.";
        UIButton *qrBtn = [BTTheme primaryButtonWithTitle:@"Scan Wi-Fi QR" target:self action:@selector(scanQrTapped)];
        UIButton *pairBtn = [BTTheme pillButtonWithTitle:@"Enter Key" target:self action:@selector(pairTapped)];
        UIStackView *pairRow = [[UIStackView alloc] initWithArrangedSubviews:@[qrBtn, pairBtn]];
        pairRow.axis = UILayoutConstraintAxisHorizontal;
        pairRow.spacing = 8;
        pairRow.distribution = UIStackViewDistributionFillEqually;
        UIStackView *pairStack = [[UIStackView alloc] initWithArrangedSubviews:@[pairTitle, pairHint, pairRow]];
        pairStack.axis = UILayoutConstraintAxisVertical;
        pairStack.spacing = 8;
        pairStack.translatesAutoresizingMaskIntoConstraints = NO;
        [pairCard addSubview:pairStack];

        UIView *playbackCard = [BTTheme cardView];
        UILabel *playTitle = [BTTheme labelWithSize:13 weight:UIFontWeightSemibold color:[BTTheme textSecondary]];
        playTitle.text = @"PLAYBACK OPTIONS";
        _focusButton = [BTTheme pillButtonWithTitle:@"Audio Focus: Auto" target:self action:@selector(focusTapped)];
        _focusButton.contentHorizontalAlignment = UIControlContentHorizontalAlignmentLeft;
        _qualityButton = [BTTheme pillButtonWithTitle:@"Video Quality: Auto" target:self action:@selector(qualityTapped)];
        _qualityButton.contentHorizontalAlignment = UIControlContentHorizontalAlignmentLeft;
        _awakeButton = [BTTheme pillButtonWithTitle:@"Keep Screen Awake: On" target:self action:@selector(awakeTapped)];
        _awakeButton.contentHorizontalAlignment = UIControlContentHorizontalAlignmentLeft;
        UIStackView *playStack = [[UIStackView alloc] initWithArrangedSubviews:@[playTitle, _focusButton, _qualityButton, _awakeButton]];
        playStack.axis = UILayoutConstraintAxisVertical;
        playStack.spacing = 8;
        playStack.translatesAutoresizingMaskIntoConstraints = NO;
        [playbackCard addSubview:playStack];

        UIView *diagCard = [BTTheme cardView];
        UILabel *diagTitle = [BTTheme labelWithSize:13 weight:UIFontWeightSemibold color:[BTTheme textSecondary]];
        diagTitle.text = @"STATUS & STORAGE";
        _diagLabel = [BTTheme labelWithSize:13 weight:UIFontWeightMedium color:[BTTheme textPrimary]];
        _diagLabel.numberOfLines = 0;
        _diagLabel.text = @"Not connected to host";
        _audioLabel = [BTTheme labelWithSize:12 weight:UIFontWeightRegular color:[BTTheme textSecondary]];
        _audioLabel.numberOfLines = 0;
        _audioLabel.text = @"Audio receiver idle";
        _cacheFeedbackLabel = [BTTheme labelWithSize:12 weight:UIFontWeightRegular color:[BTTheme textMuted]];
        _cacheFeedbackLabel.text = @"Media cache bounded to 24 MB.";

        UIButton *evictBtn = [BTTheme compactPillButtonWithTitle:@"Clear Cache" target:self action:@selector(evictTapped)];
        UIButton *clearBtn = [BTTheme compactPillButtonWithTitle:@"Clear History" target:self action:@selector(clearTapped)];
        UIStackView *btnRow = [[UIStackView alloc] initWithArrangedSubviews:@[evictBtn, clearBtn]];
        btnRow.axis = UILayoutConstraintAxisHorizontal;
        btnRow.spacing = 8;
        btnRow.distribution = UIStackViewDistributionFillEqually;

        UILabel *podLabel = [BTTheme labelWithSize:13 weight:UIFontWeightRegular color:[BTTheme textPrimary]];
        podLabel.text = @"Share motion & tactile triggers with PC";
        podLabel.numberOfLines = 2;
        UISwitch *pod = [UISwitch new];
        pod.accessibilityLabel = podLabel.text;
        [pod addTarget:self action:@selector(sensorPodChanged:) forControlEvents:UIControlEventValueChanged];
        UIStackView *podRow = [[UIStackView alloc] initWithArrangedSubviews:@[podLabel, pod]];
        podRow.spacing = 8;
        podRow.alignment = UIStackViewAlignmentCenter;

        UIStackView *diagStack = [[UIStackView alloc] initWithArrangedSubviews:@[diagTitle, _diagLabel, _audioLabel, _cacheFeedbackLabel, btnRow, podRow]];
        diagStack.axis = UILayoutConstraintAxisVertical;
        diagStack.spacing = 8;
        diagStack.translatesAutoresizingMaskIntoConstraints = NO;
        [diagCard addSubview:diagStack];

        UIView *aboutCard = [BTTheme cardView];
        NSString *ver = [NSBundle.mainBundle.infoDictionary objectForKey:@"CFBundleShortVersionString"] ?: @"0.3.2";
        UILabel *aboutTitle = [BTTheme labelWithSize:13 weight:UIFontWeightSemibold color:[BTTheme textSecondary]];
        aboutTitle.text = @"ABOUT";
        UILabel *aboutDetail = [BTTheme labelWithSize:13 weight:UIFontWeightRegular color:[BTTheme textPrimary]];
        aboutDetail.numberOfLines = 0;
        aboutDetail.text = [NSString stringWithFormat:@"BackThread Companion · Version %@", ver];
        UIStackView *aboutStack = [[UIStackView alloc] initWithArrangedSubviews:@[aboutTitle, aboutDetail]];
        aboutStack.axis = UILayoutConstraintAxisVertical;
        aboutStack.spacing = 4;
        aboutStack.translatesAutoresizingMaskIntoConstraints = NO;
        [aboutCard addSubview:aboutStack];

        UIStackView *root = [[UIStackView alloc] initWithArrangedSubviews:@[pairCard, playbackCard, diagCard, aboutCard]];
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

            [playStack.leadingAnchor constraintEqualToAnchor:playbackCard.leadingAnchor constant:14],
            [playStack.trailingAnchor constraintEqualToAnchor:playbackCard.trailingAnchor constant:-14],
            [playStack.topAnchor constraintEqualToAnchor:playbackCard.topAnchor constant:12],
            [playStack.bottomAnchor constraintEqualToAnchor:playbackCard.bottomAnchor constant:-12],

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

- (void)focusTapped { if (self.onCycleFocusPolicy) self.onCycleFocusPolicy(); }
- (void)qualityTapped { if (self.onCycleQualityCap) self.onCycleQualityCap(); }
- (void)awakeTapped { if (self.onToggleKeepAwake) self.onToggleKeepAwake(); }

- (void)setFocusPolicy:(NSString *)focusPolicy
            qualityCap:(NSString *)qualityCap
             keepAwake:(BOOL)keepAwake {
    [_focusButton setTitle:[NSString stringWithFormat:@"Audio Focus: %@", focusPolicy.length ? focusPolicy : @"Auto"]
                  forState:UIControlStateNormal];
    [_qualityButton setTitle:[NSString stringWithFormat:@"Video Quality: %@", qualityCap.length ? qualityCap : @"Auto"]
                    forState:UIControlStateNormal];
    [_awakeButton setTitle:[NSString stringWithFormat:@"Keep Screen Awake: %@", keepAwake ? @"On" : @"Off"]
                  forState:UIControlStateNormal];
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
    double bufferedMs = [pcmStats[@"bufferedBytes"] doubleValue] / 192.0;
    NSInteger delayMs = [pcmStats[@"syncAdditionalDelayMs"] integerValue];
    _diagLabel.text = [NSString stringWithFormat:@"Host: %@ · Audio buffer %.0f ms · Sync delay +%ld ms",
                       connection.length ? connection : @"Disconnected",
                       bufferedMs, (long)delayMs];

    BOOL pcmActive = [sessionStatus[@"pcmReceiverActive"] boolValue];
    BOOL indActive = [sessionStatus[@"independentMediaActive"] boolValue];
    NSString *focus = [sessionStatus[@"focusPolicy"] isKindOfClass:NSString.class] ? sessionStatus[@"focusPolicy"] : @"Auto";
    float vol = [sessionStatus[@"independentVolume"] floatValue];
    _audioLabel.text = [NSString stringWithFormat:@"PCM %@ · Media %@ · Focus %@ · Vol %.0f%%",
                        pcmActive ? @"Active" : @"Off",
                        indActive ? @"Active" : @"Idle",
                        focus,
                        vol * 100.0f];
}

@end
