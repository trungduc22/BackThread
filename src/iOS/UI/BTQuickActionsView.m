#import "BTQuickActionsView.h"
#import "BTTheme.h"

static UIColor *BTColorFromHex(NSString *hex, UIColor *fallback) {
    if (![hex isKindOfClass:NSString.class] || hex.length < 6) return fallback;
    NSString *clean = [hex hasPrefix:@"#"] ? [hex substringFromIndex:1] : hex;
    if (clean.length != 6) return fallback;
    unsigned int rgb = 0;
    if (![[NSScanner scannerWithString:clean] scanHexInt:&rgb]) return fallback;
    return [UIColor colorWithRed:((rgb >> 16) & 0xFF) / 255.0
                           green:((rgb >> 8) & 0xFF) / 255.0
                            blue:(rgb & 0xFF) / 255.0
                           alpha:1.0];
}

@implementation BTQuickActionsView {
    UIScrollView *_scroll;
    UIStackView *_rowsStack;
    UILabel *_headerLabel;
    UILabel *_feedbackLabel;
    UIStackView *_deckBar;
    UIButton *_profileButton;
    UIButton *_prevPageButton;
    UILabel *_pageLabel;
    UIButton *_nextPageButton;
    NSArray<NSDictionary *> *_actions;
    NSDictionary *_deckSnapshot;
    NSInteger _pageIndex;
    BOOL _lastLandscape;
}

- (instancetype)initWithFrame:(CGRect)frame {
    if ((self = [super initWithFrame:frame])) {
        self.backgroundColor = [BTTheme groupedBackgroundColor];
        _actions = @[];
        _pageIndex = [[NSUserDefaults standardUserDefaults] integerForKey:@"bt.deck.lastPageIndex"];

        _scroll = [UIScrollView new];
        _scroll.translatesAutoresizingMaskIntoConstraints = NO;
        [self addSubview:_scroll];

        _headerLabel = [BTTheme labelWithSize:13 weight:UIFontWeightSemibold color:[BTTheme textSecondary]];
        _headerLabel.text = @"STREAM DECK";

        _feedbackLabel = [BTTheme labelWithSize:13 weight:UIFontWeightRegular color:[BTTheme textSecondary]];
        _feedbackLabel.text = @"Tap a tile to run it on your PC.";

        _profileButton = [BTTheme compactPillButtonWithTitle:@"Profile" target:self action:@selector(cycleProfile)];
        _prevPageButton = [BTTheme compactPillButtonWithTitle:@"‹" target:self action:@selector(prevPage)];
        _pageLabel = [BTTheme labelWithSize:12 weight:UIFontWeightSemibold color:[BTTheme textSecondary]];
        _pageLabel.textAlignment = NSTextAlignmentCenter;
        _nextPageButton = [BTTheme compactPillButtonWithTitle:@"›" target:self action:@selector(nextPage)];

        _deckBar = [[UIStackView alloc] initWithArrangedSubviews:@[_profileButton, _prevPageButton, _pageLabel, _nextPageButton]];
        _deckBar.axis = UILayoutConstraintAxisHorizontal;
        _deckBar.spacing = 6;
        _deckBar.hidden = YES;

        _rowsStack = [UIStackView new];
        _rowsStack.axis = UILayoutConstraintAxisVertical;
        _rowsStack.spacing = 10;

        UIStackView *outer = [[UIStackView alloc] initWithArrangedSubviews:@[_deckBar, _feedbackLabel, _rowsStack]];
        outer.axis = UILayoutConstraintAxisVertical;
        outer.spacing = 8;
        outer.translatesAutoresizingMaskIntoConstraints = NO;
        [_scroll addSubview:outer];

        [NSLayoutConstraint activateConstraints:@[
            [_scroll.leadingAnchor constraintEqualToAnchor:self.leadingAnchor],
            [_scroll.trailingAnchor constraintEqualToAnchor:self.trailingAnchor],
            [_scroll.topAnchor constraintEqualToAnchor:self.topAnchor],
            [_scroll.bottomAnchor constraintEqualToAnchor:self.bottomAnchor],

            [outer.leadingAnchor constraintEqualToAnchor:_scroll.contentLayoutGuide.leadingAnchor constant:12],
            [outer.trailingAnchor constraintEqualToAnchor:_scroll.contentLayoutGuide.trailingAnchor constant:-12],
            [outer.topAnchor constraintEqualToAnchor:_scroll.contentLayoutGuide.topAnchor constant:10],
            [outer.bottomAnchor constraintEqualToAnchor:_scroll.contentLayoutGuide.bottomAnchor constant:-10],
            [outer.widthAnchor constraintEqualToAnchor:_scroll.frameLayoutGuide.widthAnchor constant:-24]
        ]];
        [self rebuildGrid];
    }
    return self;
}

- (void)layoutSubviews {
    [super layoutSubviews];
    BOOL landscape = self.bounds.size.width >= self.bounds.size.height;
    if (landscape != _lastLandscape) {
        _lastLandscape = landscape;
        [self rebuildGrid];
    }
}

- (void)updateActions:(NSArray<NSDictionary *> *)actions {
    _actions = [actions copy] ?: @[];
    if (!_deckSnapshot) [self rebuildGrid];
}

- (void)updateDeckSnapshot:(NSDictionary *)snapshot {
    if (![snapshot isKindOfClass:NSDictionary.class]) return;
    _deckSnapshot = [snapshot copy];
    NSString *pid = [snapshot[@"activeProfileId"] isKindOfClass:NSString.class] ? snapshot[@"activeProfileId"] : @"";
    if (pid.length) [[NSUserDefaults standardUserDefaults] setObject:pid forKey:@"bt.deck.lastProfileId"];
    [self rebuildGrid];
}

- (void)showFeedbackText:(NSString *)text {
    _feedbackLabel.text = text.length ? text : @"Tap any tile to trigger on Windows";
}

- (void)cycleProfile {
    NSArray *ids = [_deckSnapshot[@"profileIds"] isKindOfClass:NSArray.class] ? _deckSnapshot[@"profileIds"] : @[];
    if (ids.count < 2) return;
    NSString *cur = [_deckSnapshot[@"activeProfileId"] isKindOfClass:NSString.class] ? _deckSnapshot[@"activeProfileId"] : @"";
    NSUInteger idx = [ids indexOfObject:cur];
    NSUInteger next = (idx == NSNotFound) ? 0 : (idx + 1) % ids.count;
    NSString *nextId = [ids[next] isKindOfClass:NSString.class] ? ids[next] : @"";
    if (nextId.length && self.onDeckProfileSelected) {
        _pageIndex = 0;
        self.onDeckProfileSelected(nextId);
    }
}

- (void)prevPage {
    if (_pageIndex > 0) {
        _pageIndex--;
        [[NSUserDefaults standardUserDefaults] setInteger:_pageIndex forKey:@"bt.deck.lastPageIndex"];
        [self rebuildGrid];
    }
}

- (void)nextPage {
    NSArray *pages = [_deckSnapshot[@"pages"] isKindOfClass:NSArray.class] ? _deckSnapshot[@"pages"] : @[];
    if ((NSUInteger)(_pageIndex + 1) < pages.count) {
        _pageIndex++;
        [[NSUserDefaults standardUserDefaults] setInteger:_pageIndex forKey:@"bt.deck.lastPageIndex"];
        [self rebuildGrid];
    }
}

- (void)actionTapped:(UIButton *)button {
    NSString *aid = button.accessibilityIdentifier;
    if (!aid.length) return;
    [UIView animateWithDuration:0.08 animations:^{ button.transform = CGAffineTransformMakeScale(0.95, 0.95); }
                     completion:^(__unused BOOL finished) {
        [UIView animateWithDuration:0.12 animations:^{ button.transform = CGAffineTransformIdentity; }];
    }];
    _feedbackLabel.text = [NSString stringWithFormat:@"Running: %@", [button titleForState:UIControlStateNormal] ?: aid];
    if (_deckSnapshot && self.onDeckTileInvoked) {
        self.onDeckTileInvoked(aid);
    } else if (self.onActionInvoked) {
        self.onActionInvoked(aid);
    }
}

- (void)rebuildGrid {
    for (UIView *v in [_rowsStack.arrangedSubviews copy]) {
        [_rowsStack removeArrangedSubview:v];
        [v removeFromSuperview];
    }

    if (_deckSnapshot) {
        NSArray *pages = [_deckSnapshot[@"pages"] isKindOfClass:NSArray.class] ? _deckSnapshot[@"pages"] : @[];
        NSString *profName = [_deckSnapshot[@"activeProfileName"] isKindOfClass:NSString.class] ? _deckSnapshot[@"activeProfileName"] : @"Deck";
        [_profileButton setTitle:[NSString stringWithFormat:@"%@ ▾", profName] forState:UIControlStateNormal];
        if (_pageIndex < 0) _pageIndex = 0;
        if (pages.count > 0 && (NSUInteger)_pageIndex >= pages.count) _pageIndex = (NSInteger)pages.count - 1;
        _pageLabel.text = [NSString stringWithFormat:@"%ld / %lu", (long)(_pageIndex + 1), (unsigned long)MAX((NSUInteger)1, pages.count)];
        _prevPageButton.enabled = (_pageIndex > 0);
        _nextPageButton.enabled = ((NSUInteger)(_pageIndex + 1) < pages.count);
        _deckBar.hidden = NO;

        NSDictionary *page = pages.count > 0 ? pages[(NSUInteger)_pageIndex] : nil;
        NSArray *tiles = [page[@"tiles"] isKindOfClass:NSArray.class] ? page[@"tiles"] : @[];
        if (tiles.count > 0) {
            NSUInteger cols = _lastLandscape ? 4 : 3;
            [self renderTileArray:tiles columns:cols isDeck:YES];
            return;
        }
    } else {
        _deckBar.hidden = YES;
    }

    if (_actions.count == 0) {
        UIView *card = [BTTheme cardView];
        UILabel *empty = [BTTheme labelWithSize:13 weight:UIFontWeightMedium color:[BTTheme textSecondary]];
        empty.numberOfLines = 2;
        empty.text = @"No Stream Deck tiles available yet.\nConnect to your PC to sync your deck.";
        empty.translatesAutoresizingMaskIntoConstraints = NO;
        [card addSubview:empty];
        [NSLayoutConstraint activateConstraints:@[
            [empty.leadingAnchor constraintEqualToAnchor:card.leadingAnchor constant:14],
            [empty.trailingAnchor constraintEqualToAnchor:card.trailingAnchor constant:-14],
            [empty.topAnchor constraintEqualToAnchor:card.topAnchor constant:14],
            [empty.bottomAnchor constraintEqualToAnchor:card.bottomAnchor constant:-14]
        ]];
        [_rowsStack addArrangedSubview:card];
        return;
    }

    NSUInteger cols = _lastLandscape ? 3 : 2;
    [self renderTileArray:_actions columns:cols isDeck:NO];
}

- (void)renderTileArray:(NSArray<NSDictionary *> *)items columns:(NSUInteger)cols isDeck:(BOOL)isDeck {
    NSUInteger count = MIN((NSUInteger)36, items.count);
    for (NSUInteger i = 0; i < count; i += cols) {
        UIStackView *row = [UIStackView new];
        row.axis = UILayoutConstraintAxisHorizontal;
        row.spacing = 8;
        row.distribution = UIStackViewDistributionFillEqually;
        for (NSUInteger c = 0; c < cols; c++) {
            NSUInteger idx = i + c;
            if (idx < count) {
                NSDictionary *item = items[idx];
                NSString *title = [item[@"title"] isKindOfClass:NSString.class] ? item[@"title"] : @"Action";
                NSString *aid = [item[@"id"] isKindOfClass:NSString.class] ? item[@"id"] : @"";
                BOOL available = !isDeck || ![item[@"available"] isKindOfClass:NSNumber.class] || [item[@"available"] boolValue];
                UIColor *accent = isDeck ? BTColorFromHex(item[@"accentHex"], [BTTheme accentBlue]) : [BTTheme accentBlue];

                UIButton *btn = [UIButton buttonWithType:UIButtonTypeSystem];
                [btn setTitle:title forState:UIControlStateNormal];
                [btn setTitleColor:[BTTheme textPrimary] forState:UIControlStateNormal];
                [btn setTitleColor:[BTTheme textSecondary] forState:UIControlStateDisabled];
                btn.titleLabel.font = [UIFont systemFontOfSize:13 weight:UIFontWeightSemibold];
                btn.titleLabel.numberOfLines = 2;
                btn.titleLabel.textAlignment = NSTextAlignmentCenter;
                btn.backgroundColor = [BTTheme surfaceColor];
                btn.layer.cornerRadius = 12;
                btn.layer.borderWidth = 1.0;
                btn.layer.borderColor = [accent colorWithAlphaComponent:available ? 0.35 : 0.14].CGColor;
                btn.contentEdgeInsets = UIEdgeInsetsMake(10, 8, 10, 8);
                btn.enabled = available;
                btn.alpha = available ? 1.0 : 0.45;
                btn.accessibilityIdentifier = aid;
                [btn.heightAnchor constraintGreaterThanOrEqualToConstant:64].active = YES;
                [btn addTarget:self action:@selector(actionTapped:) forControlEvents:UIControlEventTouchUpInside];
                [row addArrangedSubview:btn];
            } else {
                [row addArrangedSubview:[UIView new]];
            }
        }
        [_rowsStack addArrangedSubview:row];
    }
}

@end
