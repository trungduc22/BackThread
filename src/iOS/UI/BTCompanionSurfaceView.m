#import "BTCompanionSurfaceView.h"
#import "BTPortalSurfaceView.h"
#import "BTTheme.h"

@interface BTSlotTileButton : UIButton
@property(nonatomic, copy) NSString *widgetId;
@property(nonatomic) NSInteger slotIndex;
@property(nonatomic, copy, nullable) NSString *itemPayload;
@end

@implementation BTSlotTileButton
@end

@interface BTFeedActionButton : UIButton
@property(nonatomic, copy) NSString *widgetId;
@property(nonatomic, copy) NSString *actionKind;
@property(nonatomic, copy, nullable) NSString *payloadValue;
@end

@implementation BTFeedActionButton
@end

@implementation BTCompanionSurfaceView {
    UIView *_headerCard;
    UILabel *_titleLabel;
    UILabel *_subtitleLabel;
    UIButton *_cameraButton;
    UIScrollView *_scrollView;
    UIStackView *_widgetsStack;
    BTPortalSurfaceView *_portalView;
    NSLayoutConstraint *_headerTrailingConstraint;
    NSArray<NSLayoutConstraint *> *_fullBleedPortalConstraints;

    NSDictionary *_currentDocument;
    NSArray<NSDictionary *> *_clipboardHistory;
    NSMutableDictionary<NSString *, UILabel *> *_dialLabels;
    NSMutableDictionary<NSString *, NSString *> *_dialTitles;
    NSMutableDictionary<NSString *, NSString *> *_dialPayloads;
    NSString *_activeProfileId;
}

- (BTPortalSurfaceView *)portalView {
    return _portalView;
}

- (instancetype)initWithFrame:(CGRect)frame {
    self = [super initWithFrame:frame];
    if (self) {
        _activeProfileId = @"default";
        _clipboardHistory = @[];
        _dialLabels = [NSMutableDictionary new];
        _dialTitles = [NSMutableDictionary new];
        _dialPayloads = [NSMutableDictionary new];
        self.backgroundColor = [BTTheme canvasColor];

        _portalView = [BTPortalSurfaceView new];
        _portalView.translatesAutoresizingMaskIntoConstraints = NO;
        __weak typeof(self) weakSelf = self;
        _portalView.onPortalTouch = ^(NSString *wid, NSString *kind, double nx, double ny, double dy) {
            if (weakSelf.onPortalTouch) weakSelf.onPortalTouch(wid, kind, nx, ny, dy);
        };

        [self setupLayout];
        [self updateSurfaceDocument:@{
            @"profileId": @"default",
            @"title": @"BackThread Companion",
            @"subtitle": @"Connect to PC/Mac for Minecraft HUD & Off-Screen Portal",
            @"columns": @2,
            @"widgets": @[]
        }];
    }
    return self;
}

- (void)setupLayout {
    _headerCard = [UIView new];
    _headerCard.backgroundColor = [BTTheme elevatedColor];
    _headerCard.layer.cornerRadius = 14.0;
    _headerCard.translatesAutoresizingMaskIntoConstraints = NO;
    [self addSubview:_headerCard];

    _titleLabel = [BTTheme labelWithSize:17.0 weight:UIFontWeightBold color:[BTTheme textPrimary]];
    _titleLabel.translatesAutoresizingMaskIntoConstraints = NO;
    [_headerCard addSubview:_titleLabel];

    _subtitleLabel = [BTTheme labelWithSize:12.0 weight:UIFontWeightRegular color:[BTTheme textSecondary]];
    _subtitleLabel.numberOfLines = 2;
    _subtitleLabel.translatesAutoresizingMaskIntoConstraints = NO;
    [_headerCard addSubview:_subtitleLabel];

    _cameraButton = [UIButton buttonWithType:UIButtonTypeSystem];
    [_cameraButton setTitle:@"Camera" forState:UIControlStateNormal];
    _cameraButton.titleLabel.font = [UIFont systemFontOfSize:12.5 weight:UIFontWeightSemibold];
    _cameraButton.backgroundColor = [[BTTheme accentTeal] colorWithAlphaComponent:0.18];
    [_cameraButton setTitleColor:[BTTheme accentTeal] forState:UIControlStateNormal];
    _cameraButton.layer.cornerRadius = 9.0;
    _cameraButton.contentEdgeInsets = UIEdgeInsetsMake(6, 10, 6, 10);
    _cameraButton.translatesAutoresizingMaskIntoConstraints = NO;
    [_cameraButton addTarget:self action:@selector(cameraPressed) forControlEvents:UIControlEventTouchUpInside];
    [_headerCard addSubview:_cameraButton];

    _scrollView = [UIScrollView new];
    _scrollView.alwaysBounceVertical = YES;
    _scrollView.translatesAutoresizingMaskIntoConstraints = NO;
    [self addSubview:_scrollView];

    _widgetsStack = [UIStackView new];
    _widgetsStack.axis = UILayoutConstraintAxisVertical;
    _widgetsStack.spacing = 12.0;
    _widgetsStack.translatesAutoresizingMaskIntoConstraints = NO;
    [_scrollView addSubview:_widgetsStack];

    _fullBleedPortalConstraints = @[
        [_portalView.leadingAnchor constraintEqualToAnchor:self.leadingAnchor],
        [_portalView.trailingAnchor constraintEqualToAnchor:self.trailingAnchor],
        [_portalView.topAnchor constraintEqualToAnchor:self.topAnchor],
        [_portalView.bottomAnchor constraintEqualToAnchor:self.bottomAnchor]
    ];

    UILayoutGuide *safe = self.safeAreaLayoutGuide;
    _headerTrailingConstraint = [_headerCard.trailingAnchor constraintEqualToAnchor:safe.trailingAnchor constant:-12];
    [NSLayoutConstraint activateConstraints:@[
        [_headerCard.topAnchor constraintEqualToAnchor:safe.topAnchor constant:8],
        [_headerCard.leadingAnchor constraintEqualToAnchor:safe.leadingAnchor constant:12],
        _headerTrailingConstraint,

        [_titleLabel.topAnchor constraintEqualToAnchor:_headerCard.topAnchor constant:10],
        [_titleLabel.leadingAnchor constraintEqualToAnchor:_headerCard.leadingAnchor constant:12],
        [_titleLabel.trailingAnchor constraintLessThanOrEqualToAnchor:_cameraButton.leadingAnchor constant:-8],

        [_subtitleLabel.topAnchor constraintEqualToAnchor:_titleLabel.bottomAnchor constant:2],
        [_subtitleLabel.leadingAnchor constraintEqualToAnchor:_headerCard.leadingAnchor constant:12],
        [_subtitleLabel.trailingAnchor constraintLessThanOrEqualToAnchor:_cameraButton.leadingAnchor constant:-8],
        [_subtitleLabel.bottomAnchor constraintEqualToAnchor:_headerCard.bottomAnchor constant:-10],

        [_cameraButton.centerYAnchor constraintEqualToAnchor:_headerCard.centerYAnchor],
        [_cameraButton.trailingAnchor constraintEqualToAnchor:_headerCard.trailingAnchor constant:-12],

        [_scrollView.topAnchor constraintEqualToAnchor:_headerCard.bottomAnchor constant:10],
        [_scrollView.leadingAnchor constraintEqualToAnchor:safe.leadingAnchor],
        [_scrollView.trailingAnchor constraintEqualToAnchor:safe.trailingAnchor],
        [_scrollView.bottomAnchor constraintEqualToAnchor:safe.bottomAnchor],

        [_widgetsStack.topAnchor constraintEqualToAnchor:_scrollView.contentLayoutGuide.topAnchor constant:4],
        [_widgetsStack.bottomAnchor constraintEqualToAnchor:_scrollView.contentLayoutGuide.bottomAnchor constant:-16],
        [_widgetsStack.leadingAnchor constraintEqualToAnchor:_scrollView.frameLayoutGuide.leadingAnchor constant:12],
        [_widgetsStack.trailingAnchor constraintEqualToAnchor:_scrollView.frameLayoutGuide.trailingAnchor constant:-12]
    ]];
}

- (void)setFullScreenOverlayMode:(BOOL)fullScreenOverlayMode {
    if (_fullScreenOverlayMode == fullScreenOverlayMode) return;
    _fullScreenOverlayMode = fullScreenOverlayMode;
    _headerTrailingConstraint.constant = fullScreenOverlayMode ? -142.0 : -12.0;
    [self rebuildWidgets];
}

- (void)cameraPressed {
    if (self.onCameraTapped) self.onCameraTapped();
}

- (void)updateSurfaceDocument:(NSDictionary *)document {
    if (![document isKindOfClass:NSDictionary.class]) return;
    _currentDocument = document;
    NSString *pid = [document[@"profileId"] isKindOfClass:NSString.class] ? document[@"profileId"] : @"default";
    _activeProfileId = pid;
    _titleLabel.text = [document[@"title"] isKindOfClass:NSString.class] ? document[@"title"] : @"Companion";
    _subtitleLabel.text = [document[@"subtitle"] isKindOfClass:NSString.class] ? document[@"subtitle"] : @"";
    [self rebuildWidgets];
}

- (void)updateClipboardHistory:(NSArray<NSDictionary *> *)history {
    _clipboardHistory = history ?: @[];
    if ([_activeProfileId isEqualToString:@"default"]) {
        [self rebuildWidgets];
    }
}

- (void)updatePortalJpegData:(NSData *)jpegData width:(uint16_t)width height:(uint16_t)height {
    [_portalView updateFrameWithJpegData:jpegData width:width height:height];
}

- (void)rebuildWidgets {
    [NSLayoutConstraint deactivateConstraints:_fullBleedPortalConstraints];
    if (_portalView.superview == self) {
        [_portalView removeFromSuperview];
    }

    for (UIView *v in [_widgetsStack.arrangedSubviews copy]) {
        [_widgetsStack removeArrangedSubview:v];
        [v removeFromSuperview];
    }
    [_dialLabels removeAllObjects];
    [_dialTitles removeAllObjects];
    [_dialPayloads removeAllObjects];

    NSArray *widgets = [_currentDocument[@"widgets"] isKindOfClass:NSArray.class] ? _currentDocument[@"widgets"] : @[];
    NSDictionary *firstPortal = nil;
    for (id raw in widgets) {
        if (![raw isKindOfClass:NSDictionary.class]) continue;
        NSDictionary *w = raw;
        if ([w[@"type"] isKindOfClass:NSString.class] && [[w[@"type"] lowercaseString] isEqualToString:@"window_portal"]) {
            firstPortal = w;
            break;
        }
    }

    if (_fullScreenOverlayMode && firstPortal && (widgets.count == 1 || [_activeProfileId isEqualToString:@"window_portal"])) {
        NSString *wid = [firstPortal[@"portalWindowId"] isKindOfClass:NSString.class] ? firstPortal[@"portalWindowId"] : @"";
        _portalView.windowId = wid;
        [_portalView setFullBleed:YES];
        _headerCard.hidden = YES;
        _scrollView.hidden = YES;
        [self addSubview:_portalView];
        [NSLayoutConstraint activateConstraints:_fullBleedPortalConstraints];
        return;
    }

    [_portalView setFullBleed:NO];
    _headerCard.hidden = NO;
    _scrollView.hidden = NO;

    for (id raw in widgets) {
        if (![raw isKindOfClass:NSDictionary.class]) continue;
        NSDictionary *w = raw;
        NSString *type = [w[@"type"] isKindOfClass:NSString.class] ? [w[@"type"] lowercaseString] : @"";

        if ([type isEqualToString:@"window_portal"]) {
            NSString *wid = [w[@"portalWindowId"] isKindOfClass:NSString.class] ? w[@"portalWindowId"] : @"";
            _portalView.windowId = wid;
            UIView *wrap = [UIView new];
            wrap.translatesAutoresizingMaskIntoConstraints = NO;
            [wrap addSubview:_portalView];
            [NSLayoutConstraint activateConstraints:@[
                [_portalView.topAnchor constraintEqualToAnchor:wrap.topAnchor],
                [_portalView.bottomAnchor constraintEqualToAnchor:wrap.bottomAnchor],
                [_portalView.leadingAnchor constraintEqualToAnchor:wrap.leadingAnchor],
                [_portalView.trailingAnchor constraintEqualToAnchor:wrap.trailingAnchor],
                [_portalView.heightAnchor constraintEqualToConstant:300.0]
            ]];
            [_widgetsStack addArrangedSubview:wrap];
        } else if ([type isEqualToString:@"gauge"]) {
            [_widgetsStack addArrangedSubview:[self buildGaugeCard:w]];
        } else if ([type isEqualToString:@"slot_grid"]) {
            [_widgetsStack addArrangedSubview:[self buildSlotGridCard:w]];
        } else if ([type isEqualToString:@"button_pad"]) {
            [_widgetsStack addArrangedSubview:[self buildButtonPad:w]];
        } else if ([type isEqualToString:@"dial"]) {
            [_widgetsStack addArrangedSubview:[self buildDialCard:w]];
        } else if ([type isEqualToString:@"feed"]) {
            [_widgetsStack addArrangedSubview:[self buildFeedCard:w]];
        }
    }

    /* Always show Shared Clipboard quick tray at the bottom of default mode */
    if ([_activeProfileId isEqualToString:@"default"] && _clipboardHistory.count > 0) {
        [_widgetsStack addArrangedSubview:[self buildLocalClipboardCard]];
    }
}

- (UIView *)buildGaugeCard:(NSDictionary *)w {
    UIView *card = [UIView new];
    card.backgroundColor = [BTTheme elevatedColor];
    card.layer.cornerRadius = 11.0;

    NSString *label = [w[@"label"] isKindOfClass:NSString.class] ? w[@"label"] : @"Metric";
    NSString *unit = [w[@"unit"] isKindOfClass:NSString.class] ? w[@"unit"] : @"";
    double val = [w[@"value"] isKindOfClass:NSNumber.class] ? [w[@"value"] doubleValue] : 0.0;
    double maxVal = [w[@"maxValue"] isKindOfClass:NSNumber.class] ? MAX(1.0, [w[@"maxValue"] doubleValue]) : 100.0;
    float frac = (float)MAX(0.0, MIN(1.0, val / maxVal));

    UILabel *lbl = [BTTheme labelWithSize:12.5 weight:UIFontWeightSemibold color:[BTTheme textPrimary]];
    lbl.text = [NSString stringWithFormat:@"%@: %.0f / %.0f %@", label, val, maxVal, unit];
    lbl.translatesAutoresizingMaskIntoConstraints = NO;
    [card addSubview:lbl];

    UIProgressView *bar = [[UIProgressView alloc] initWithProgressViewStyle:UIProgressViewStyleDefault];
    bar.progress = frac;
    bar.progressTintColor = [self colorFromHex:w[@"colorHex"] fallback:[BTTheme accentTeal]];
    bar.translatesAutoresizingMaskIntoConstraints = NO;
    [card addSubview:bar];

    [NSLayoutConstraint activateConstraints:@[
        [lbl.topAnchor constraintEqualToAnchor:card.topAnchor constant:8],
        [lbl.leadingAnchor constraintEqualToAnchor:card.leadingAnchor constant:12],
        [lbl.trailingAnchor constraintEqualToAnchor:card.trailingAnchor constant:-12],
        [bar.topAnchor constraintEqualToAnchor:lbl.bottomAnchor constant:6],
        [bar.leadingAnchor constraintEqualToAnchor:card.leadingAnchor constant:12],
        [bar.trailingAnchor constraintEqualToAnchor:card.trailingAnchor constant:-12],
        [bar.bottomAnchor constraintEqualToAnchor:card.bottomAnchor constant:-10]
    ]];
    return card;
}

- (UIView *)buildSlotGridCard:(NSDictionary *)w {
    UIView *card = [UIView new];
    card.backgroundColor = [BTTheme elevatedColor];
    card.layer.cornerRadius = 12.0;

    NSString *wid = [w[@"id"] isKindOfClass:NSString.class] ? w[@"id"] : @"grid";
    NSString *label = [w[@"label"] isKindOfClass:NSString.class] ? w[@"label"] : @"Slots";
    UILabel *lbl = [BTTheme labelWithSize:12.5 weight:UIFontWeightBold color:[BTTheme textSecondary]];
    lbl.text = label;
    lbl.translatesAutoresizingMaskIntoConstraints = NO;
    [card addSubview:lbl];

    UIStackView *rowsStack = [UIStackView new];
    rowsStack.axis = UILayoutConstraintAxisVertical;
    rowsStack.spacing = 4.0;
    rowsStack.translatesAutoresizingMaskIntoConstraints = NO;
    [card addSubview:rowsStack];

    NSArray *slots = [w[@"slots"] isKindOfClass:NSArray.class] ? w[@"slots"] : @[];
    NSUInteger cols = MIN(9u, MAX(1u, slots.count));
    if (slots.count > 9) cols = 9u;

    for (NSUInteger base = 0; base < slots.count; base += cols) {
        UIStackView *row = [UIStackView new];
        row.axis = UILayoutConstraintAxisHorizontal;
        row.spacing = 4.0;
        row.distribution = UIStackViewDistributionFillEqually;

        for (NSUInteger c = 0; c < cols; c++) {
            NSUInteger idx = base + c;
            if (idx >= slots.count) {
                [row addArrangedSubview:[UIView new]];
                continue;
            }
            NSDictionary *slot = [slots[idx] isKindOfClass:NSDictionary.class] ? slots[idx] : @{};
            [row addArrangedSubview:[self buildSlotTile:slot widgetId:wid]];
        }
        [rowsStack addArrangedSubview:row];
    }

    [NSLayoutConstraint activateConstraints:@[
        [lbl.topAnchor constraintEqualToAnchor:card.topAnchor constant:8],
        [lbl.leadingAnchor constraintEqualToAnchor:card.leadingAnchor constant:10],
        [lbl.trailingAnchor constraintEqualToAnchor:card.trailingAnchor constant:-10],
        [rowsStack.topAnchor constraintEqualToAnchor:lbl.bottomAnchor constant:6],
        [rowsStack.leadingAnchor constraintEqualToAnchor:card.leadingAnchor constant:8],
        [rowsStack.trailingAnchor constraintEqualToAnchor:card.trailingAnchor constant:-8],
        [rowsStack.bottomAnchor constraintEqualToAnchor:card.bottomAnchor constant:-8]
    ]];
    return card;
}

- (UIView *)buildSlotTile:(NSDictionary *)slot widgetId:(NSString *)widgetId {
    NSInteger slotIdx = [slot[@"slotIndex"] isKindOfClass:NSNumber.class] ? [slot[@"slotIndex"] integerValue] : 0;
    NSString *name = [slot[@"name"] isKindOfClass:NSString.class] ? slot[@"name"] : @"";
    NSString *itemId = [slot[@"itemId"] isKindOfClass:NSString.class] ? slot[@"itemId"] : @"";
    NSInteger count = [slot[@"count"] isKindOfClass:NSNumber.class] ? [slot[@"count"] integerValue] : 0;
    NSInteger dmg = [slot[@"durability"] isKindOfClass:NSNumber.class] ? [slot[@"durability"] integerValue] : 0;
    NSInteger maxDmg = [slot[@"maxDurability"] isKindOfClass:NSNumber.class] ? [slot[@"maxDurability"] integerValue] : 0;
    BOOL selected = [slot[@"selected"] isKindOfClass:NSNumber.class] && [slot[@"selected"] boolValue];
    BOOL enchanted = [slot[@"enchanted"] isKindOfClass:NSNumber.class] && [slot[@"enchanted"] boolValue];

    BTSlotTileButton *btn = [BTSlotTileButton buttonWithType:UIButtonTypeCustom];
    btn.widgetId = widgetId;
    btn.slotIndex = slotIdx;
    btn.itemPayload = itemId;
    btn.backgroundColor = name.length > 0
        ? [self colorFromHex:slot[@"colorHex"] fallback:[UIColor colorWithWhite:0.16 alpha:1.0]]
        : [UIColor colorWithWhite:0.10 alpha:0.9];
    btn.layer.cornerRadius = 6.0;
    btn.layer.borderWidth = selected ? 2.0 : (enchanted ? 1.5 : 0.7);
    btn.layer.borderColor = selected
        ? [BTTheme accentAmber].CGColor
        : (enchanted ? [UIColor colorWithRed:0.68 green:0.42 blue:1.0 alpha:0.9].CGColor : [UIColor colorWithWhite:1.0 alpha:0.12].CGColor);
    [btn addTarget:self action:@selector(slotTileTapped:) forControlEvents:UIControlEventTouchUpInside];

    UILongPressGestureRecognizer *lp = [[UILongPressGestureRecognizer alloc] initWithTarget:self action:@selector(slotTileLongPressed:)];
    lp.minimumPressDuration = 0.45;
    [btn addGestureRecognizer:lp];
    [btn.heightAnchor constraintEqualToConstant:44.0].active = YES;

    if (name.length > 0) {
        UILabel *abbr = [BTTheme labelWithSize:9.5 weight:UIFontWeightBold color:[UIColor whiteColor]];
        abbr.text = name.length > 6 ? [name substringToIndex:6] : name;
        abbr.textAlignment = NSTextAlignmentCenter;
        abbr.numberOfLines = 2;
        abbr.translatesAutoresizingMaskIntoConstraints = NO;
        abbr.userInteractionEnabled = NO;
        [btn addSubview:abbr];
        [NSLayoutConstraint activateConstraints:@[
            [abbr.centerXAnchor constraintEqualToAnchor:btn.centerXAnchor],
            [abbr.centerYAnchor constraintEqualToAnchor:btn.centerYAnchor constant:-2],
            [abbr.leadingAnchor constraintEqualToAnchor:btn.leadingAnchor constant:2],
            [abbr.trailingAnchor constraintEqualToAnchor:btn.trailingAnchor constant:-2]
        ]];
    }

    if (count > 1) {
        UILabel *cnt = [BTTheme labelWithSize:9.5 weight:UIFontWeightHeavy color:[UIColor whiteColor]];
        cnt.text = [NSString stringWithFormat:@"%ld", (long)count];
        cnt.translatesAutoresizingMaskIntoConstraints = NO;
        cnt.userInteractionEnabled = NO;
        [btn addSubview:cnt];
        [NSLayoutConstraint activateConstraints:@[
            [cnt.trailingAnchor constraintEqualToAnchor:btn.trailingAnchor constant:-3],
            [cnt.bottomAnchor constraintEqualToAnchor:btn.bottomAnchor constant:-3]
        ]];
    }

    if (maxDmg > 0 && dmg > 0) {
        double ratio = MAX(0.0, MIN(1.0, (double)(maxDmg - dmg) / (double)maxDmg));
        UIView *track = [UIView new];
        track.backgroundColor = [UIColor blackColor];
        track.translatesAutoresizingMaskIntoConstraints = NO;
        track.userInteractionEnabled = NO;
        UIView *fill = [UIView new];
        fill.backgroundColor = ratio > 0.5 ? [BTTheme accentGreen] : (ratio > 0.2 ? [BTTheme accentAmber] : [UIColor systemRedColor]);
        fill.translatesAutoresizingMaskIntoConstraints = NO;
        fill.userInteractionEnabled = NO;
        [track addSubview:fill];
        [btn addSubview:track];
        [NSLayoutConstraint activateConstraints:@[
            [track.leadingAnchor constraintEqualToAnchor:btn.leadingAnchor constant:3],
            [track.trailingAnchor constraintEqualToAnchor:btn.trailingAnchor constant:-3],
            [track.bottomAnchor constraintEqualToAnchor:btn.bottomAnchor constant:-2],
            [track.heightAnchor constraintEqualToConstant:3.0],
            [fill.leadingAnchor constraintEqualToAnchor:track.leadingAnchor],
            [fill.topAnchor constraintEqualToAnchor:track.topAnchor],
            [fill.bottomAnchor constraintEqualToAnchor:track.bottomAnchor],
            [fill.widthAnchor constraintEqualToAnchor:track.widthAnchor multiplier:MAX(0.05, ratio)]
        ]];
    }

    return btn;
}

- (void)slotTileTapped:(BTSlotTileButton *)sender {
    if (self.onSurfaceEvent) {
        self.onSurfaceEvent(_activeProfileId ?: @"default", sender.widgetId, @"slot_tap", @(sender.slotIndex), nil, sender.itemPayload);
    }
}

- (void)slotTileLongPressed:(UILongPressGestureRecognizer *)gr {
    if (gr.state != UIGestureRecognizerStateBegan) return;
    if ([gr.view isKindOfClass:BTSlotTileButton.class]) {
        BTSlotTileButton *sender = (BTSlotTileButton *)gr.view;
        if (self.onSurfaceEvent) {
            self.onSurfaceEvent(_activeProfileId ?: @"default", sender.widgetId, @"slot_long_press", @(sender.slotIndex), nil, sender.itemPayload);
        }
    }
}

- (UIView *)buildButtonPad:(NSDictionary *)w {
    NSString *wid = [w[@"id"] isKindOfClass:NSString.class] ? w[@"id"] : @"btn";
    NSString *label = [w[@"label"] isKindOfClass:NSString.class] ? w[@"label"] : @"Action";
    NSString *sub = [w[@"sublabel"] isKindOfClass:NSString.class] ? w[@"sublabel"] : nil;
    NSString *act = [w[@"actionId"] isKindOfClass:NSString.class] ? w[@"actionId"] : @"button_tap";
    NSString *payload = [w[@"payload"] isKindOfClass:NSString.class] ? w[@"payload"] : nil;

    BTFeedActionButton *btn = [BTFeedActionButton buttonWithType:UIButtonTypeSystem];
    btn.widgetId = wid;
    btn.actionKind = act;
    btn.payloadValue = payload;
    btn.backgroundColor = [[self colorFromHex:w[@"colorHex"] fallback:[BTTheme accentTeal]] colorWithAlphaComponent:0.22];
    [btn setTitleColor:[BTTheme textPrimary] forState:UIControlStateNormal];
    btn.titleLabel.font = [UIFont systemFontOfSize:14.0 weight:UIFontWeightSemibold];
    [btn setTitle:(sub.length ? [NSString stringWithFormat:@"%@ (%@)", label, sub] : label) forState:UIControlStateNormal];
    btn.layer.cornerRadius = 11.0;
    btn.contentEdgeInsets = UIEdgeInsetsMake(12, 14, 12, 14);
    [btn addTarget:self action:@selector(buttonPadTapped:) forControlEvents:UIControlEventTouchUpInside];
    return btn;
}

- (void)buttonPadTapped:(BTFeedActionButton *)sender {
    if ([sender.actionKind isEqualToString:@"camera_request"]) {
        if (self.onCameraTapped) self.onCameraTapped();
        return;
    }
    if (self.onSurfaceEvent) {
        self.onSurfaceEvent(_activeProfileId ?: @"default", sender.widgetId, sender.actionKind, nil, nil, sender.payloadValue);
    }
}

- (UIView *)buildDialCard:(NSDictionary *)w {
    UIView *card = [UIView new];
    card.backgroundColor = [BTTheme elevatedColor];
    card.layer.cornerRadius = 11.0;

    NSString *wid = [w[@"id"] isKindOfClass:NSString.class] ? w[@"id"] : @"dial";
    NSString *label = [w[@"label"] isKindOfClass:NSString.class] ? w[@"label"] : @"Dial";
    NSString *payload = [w[@"payload"] isKindOfClass:NSString.class] ? w[@"payload"] : nil;
    float val = [w[@"value"] isKindOfClass:NSNumber.class] ? [w[@"value"] floatValue] : 50.0f;
    float maxVal = [w[@"maxValue"] isKindOfClass:NSNumber.class] ? MAX(1.0f, [w[@"maxValue"] floatValue]) : 100.0f;

    UILabel *lbl = [BTTheme labelWithSize:13.0 weight:UIFontWeightSemibold color:[BTTheme textPrimary]];
    lbl.text = [NSString stringWithFormat:@"%@: %.0f", label, val];
    lbl.translatesAutoresizingMaskIntoConstraints = NO;
    [card addSubview:lbl];

    UISlider *slider = [UISlider new];
    slider.minimumValue = 0.0f;
    slider.maximumValue = maxVal;
    slider.value = val;
    slider.accessibilityIdentifier = wid;
    _dialLabels[wid] = lbl;
    _dialTitles[wid] = label;
    if (payload) _dialPayloads[wid] = payload;
    slider.translatesAutoresizingMaskIntoConstraints = NO;
    [slider addTarget:self action:@selector(dialChanged:) forControlEvents:UIControlEventValueChanged];
    [card addSubview:slider];

    [NSLayoutConstraint activateConstraints:@[
        [lbl.topAnchor constraintEqualToAnchor:card.topAnchor constant:8],
        [lbl.leadingAnchor constraintEqualToAnchor:card.leadingAnchor constant:12],
        [slider.topAnchor constraintEqualToAnchor:lbl.bottomAnchor constant:4],
        [slider.leadingAnchor constraintEqualToAnchor:card.leadingAnchor constant:12],
        [slider.trailingAnchor constraintEqualToAnchor:card.trailingAnchor constant:-12],
        [slider.bottomAnchor constraintEqualToAnchor:card.bottomAnchor constant:-8]
    ]];
    return card;
}

- (void)dialChanged:(UISlider *)sender {
    NSString *wid = sender.accessibilityIdentifier ?: @"dial";
    UILabel *lbl = _dialLabels[wid];
    NSString *title = _dialTitles[wid] ?: @"Dial";
    if (lbl) lbl.text = [NSString stringWithFormat:@"%@: %.0f", title, sender.value];
    if (self.onSurfaceEvent) {
        self.onSurfaceEvent(_activeProfileId ?: @"default", wid, @"dial_change", nil, @(sender.value), _dialPayloads[wid]);
    }
}

- (UIView *)buildFeedCard:(NSDictionary *)w {
    UIView *card = [UIView new];
    card.backgroundColor = [BTTheme elevatedColor];
    card.layer.cornerRadius = 11.0;

    UIStackView *stack = [UIStackView new];
    stack.axis = UILayoutConstraintAxisVertical;
    stack.spacing = 6.0;
    stack.translatesAutoresizingMaskIntoConstraints = NO;
    [card addSubview:stack];

    UILabel *hdr = [BTTheme labelWithSize:12.5 weight:UIFontWeightBold color:[BTTheme textSecondary]];
    hdr.text = [w[@"label"] isKindOfClass:NSString.class] ? w[@"label"] : @"Feed";
    [stack addArrangedSubview:hdr];

    NSString *wid = [w[@"id"] isKindOfClass:NSString.class] ? w[@"id"] : @"feed";
    NSArray *feed = [w[@"feed"] isKindOfClass:NSArray.class] ? w[@"feed"] : @[];
    for (id raw in feed) {
        if (![raw isKindOfClass:NSDictionary.class]) continue;
        NSDictionary *entry = raw;
        NSString *t = [entry[@"title"] isKindOfClass:NSString.class] ? entry[@"title"] : @"Item";
        NSString *sub = [entry[@"subtitle"] isKindOfClass:NSString.class] ? entry[@"subtitle"] : @"";
        BTFeedActionButton *row = [BTFeedActionButton buttonWithType:UIButtonTypeSystem];
        row.widgetId = wid;
        row.actionKind = [entry[@"actionId"] isKindOfClass:NSString.class] ? entry[@"actionId"] : @"feed_tap";
        row.payloadValue = [entry[@"payload"] isKindOfClass:NSString.class] ? entry[@"payload"] : sub;
        row.contentHorizontalAlignment = UIControlContentHorizontalAlignmentLeft;
        [row setTitle:[NSString stringWithFormat:@"[%@] %@", t, sub] forState:UIControlStateNormal];
        [row setTitleColor:[BTTheme textPrimary] forState:UIControlStateNormal];
        row.titleLabel.font = [UIFont systemFontOfSize:12.5 weight:UIFontWeightRegular];
        [row addTarget:self action:@selector(feedRowTapped:) forControlEvents:UIControlEventTouchUpInside];
        [stack addArrangedSubview:row];
    }

    [NSLayoutConstraint activateConstraints:@[
        [stack.topAnchor constraintEqualToAnchor:card.topAnchor constant:10],
        [stack.bottomAnchor constraintEqualToAnchor:card.bottomAnchor constant:-10],
        [stack.leadingAnchor constraintEqualToAnchor:card.leadingAnchor constant:12],
        [stack.trailingAnchor constraintEqualToAnchor:card.trailingAnchor constant:-12]
    ]];
    return card;
}

- (UIView *)buildLocalClipboardCard {
    UIView *card = [UIView new];
    card.backgroundColor = [BTTheme elevatedColor];
    card.layer.cornerRadius = 11.0;

    UIStackView *stack = [UIStackView new];
    stack.axis = UILayoutConstraintAxisVertical;
    stack.spacing = 6.0;
    stack.translatesAutoresizingMaskIntoConstraints = NO;
    [card addSubview:stack];

    UILabel *hdr = [BTTheme labelWithSize:12.5 weight:UIFontWeightBold color:[BTTheme textSecondary]];
    hdr.text = @"Local Clipboard Mesh (Tap to Copy / Ask LiteChat)";
    [stack addArrangedSubview:hdr];

    NSUInteger limit = MIN(4u, _clipboardHistory.count);
    for (NSUInteger i = 0; i < limit; i++) {
        NSDictionary *entry = _clipboardHistory[i];
        UIStackView *row = [UIStackView new];
        row.axis = UILayoutConstraintAxisHorizontal;
        row.spacing = 6.0;

        BTFeedActionButton *copyBtn = [BTFeedActionButton buttonWithType:UIButtonTypeSystem];
        copyBtn.actionKind = @"local_clip_copy";
        copyBtn.payloadValue = [entry[@"id"] isKindOfClass:NSString.class] ? entry[@"id"] : @"";
        copyBtn.contentHorizontalAlignment = UIControlContentHorizontalAlignmentLeft;
        [copyBtn setTitle:[NSString stringWithFormat:@"[%@] %@", entry[@"originName"] ?: @"Peer", entry[@"preview"] ?: @""] forState:UIControlStateNormal];
        [copyBtn setTitleColor:[BTTheme textPrimary] forState:UIControlStateNormal];
        copyBtn.titleLabel.font = [UIFont systemFontOfSize:12.0 weight:UIFontWeightRegular];
        [copyBtn addTarget:self action:@selector(feedRowTapped:) forControlEvents:UIControlEventTouchUpInside];
        [row addArrangedSubview:copyBtn];

        if ([entry[@"text"] isKindOfClass:NSString.class]) {
            BTFeedActionButton *aiBtn = [BTFeedActionButton buttonWithType:UIButtonTypeSystem];
            aiBtn.actionKind = @"drop_to_litechat";
            aiBtn.payloadValue = entry[@"text"];
            [aiBtn setTitle:@"LiteChat" forState:UIControlStateNormal];
            [aiBtn setTitleColor:[BTTheme accentTeal] forState:UIControlStateNormal];
            aiBtn.titleLabel.font = [UIFont systemFontOfSize:11.5 weight:UIFontWeightSemibold];
            [aiBtn setContentHuggingPriority:UILayoutPriorityRequired forAxis:UILayoutConstraintAxisHorizontal];
            [aiBtn addTarget:self action:@selector(feedRowTapped:) forControlEvents:UIControlEventTouchUpInside];
            [row addArrangedSubview:aiBtn];
        }
        [stack addArrangedSubview:row];
    }

    [NSLayoutConstraint activateConstraints:@[
        [stack.topAnchor constraintEqualToAnchor:card.topAnchor constant:10],
        [stack.bottomAnchor constraintEqualToAnchor:card.bottomAnchor constant:-10],
        [stack.leadingAnchor constraintEqualToAnchor:card.leadingAnchor constant:12],
        [stack.trailingAnchor constraintEqualToAnchor:card.trailingAnchor constant:-12]
    ]];
    return card;
}

- (void)feedRowTapped:(BTFeedActionButton *)sender {
    if ([sender.actionKind isEqualToString:@"local_clip_copy"] && self.onClipboardPasteTapped && sender.payloadValue.length) {
        self.onClipboardPasteTapped(sender.payloadValue);
        return;
    }
    if ([sender.actionKind isEqualToString:@"drop_to_litechat"] && self.onDropToLiteChatTapped) {
        self.onDropToLiteChatTapped(sender.payloadValue);
        return;
    }
    if (self.onSurfaceEvent) {
        self.onSurfaceEvent(_activeProfileId ?: @"default", sender.widgetId ?: @"feed", sender.actionKind ?: @"feed_tap", nil, nil, sender.payloadValue);
    }
}

- (UIColor *)colorFromHex:(id)rawHex fallback:(UIColor *)fallback {
    if (![rawHex isKindOfClass:NSString.class]) return fallback;
    NSString *clean = [[rawHex stringByTrimmingCharactersInSet:[NSCharacterSet whitespaceAndNewlineCharacterSet]] stringByReplacingOccurrencesOfString:@"#" withString:@""];
    if (clean.length != 6) return fallback;
    unsigned int rgb = 0;
    if (![[NSScanner scannerWithString:clean] scanHexInt:&rgb]) return fallback;
    return [UIColor colorWithRed:((rgb >> 16) & 0xFF) / 255.0
                           green:((rgb >> 8) & 0xFF) / 255.0
                            blue:(rgb & 0xFF) / 255.0
                           alpha:1.0];
}

@end
