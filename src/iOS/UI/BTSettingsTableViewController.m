#import "BTSettingsTableViewController.h"
#import "BTTheme.h"

typedef NS_ENUM(NSInteger, BTSettingsSection) {
    BTSettingsSectionPairing = 0,
    BTSettingsSectionMeshKvm = 1,
    BTSettingsSectionPlayback = 2,
    BTSettingsSectionDiagnostics = 3,
    BTSettingsSectionAbout = 4,
    BTSettingsSectionCount = 5
};

@implementation BTSettingsTableViewController {
    NSString *_connectionText;
    BOOL _connected;
    NSString *_audioSummary;
    NSString *_cacheFooter;
    NSString *_focusPolicy;
    NSString *_qualityCap;
    BOOL _keepAwake;
    BOOL _sensorPodEnabled;
    NSString *_hidSummary;
    BOOL _hidActive;
    NSString *_lastDropSummary;
    NSString *_lastDropPath;
    NSString *_dropStatusMessage;
}

- (instancetype)initWithNativeStyle {
    UITableViewStyle style = UITableViewStyleGrouped;
#if defined(__IPHONE_13_0) && __IPHONE_OS_VERSION_MAX_ALLOWED >= __IPHONE_13_0
    if (@available(iOS 13.0, *)) {
        style = UITableViewStyleInsetGrouped;
    }
#endif
    if ((self = [super initWithStyle:style])) {
        self.title = @"Settings";
        _connectionText = @"Waiting for USB or Wi-Fi host";
        _audioSummary = @"48 kHz Stereo PCM · Ready";
        _cacheFooter = @"Media cache bounded to 24 MB.";
        _focusPolicy = @"Auto";
        _qualityCap = @"auto";
        _keepAwake = YES;
        _sensorPodEnabled = NO;
        _hidSummary = @"Checking SpringBoard tweak...";
        _hidActive = NO;
        _lastDropSummary = @"None yet";
        _lastDropPath = @"";
        _dropStatusMessage = @"Received files save to Files/BackThreadDrop (Photos also to Camera Roll).";
    }
    return self;
}

- (void)viewDidLoad {
    [super viewDidLoad];
    self.navigationItem.largeTitleDisplayMode = UINavigationItemLargeTitleDisplayModeAlways;
    self.tableView.backgroundColor = [BTTheme groupedBackgroundColor];
    self.tableView.separatorColor = [BTTheme hairlineColor];
    self.tableView.indicatorStyle = UIScrollViewIndicatorStyleDefault;
    self.tableView.cellLayoutMarginsFollowReadableWidth = YES;
}

- (void)updateConnectionText:(NSString *)text connected:(BOOL)connected {
    _connectionText = text.length ? [text copy] : @"Waiting for USB or Wi-Fi host";
    _connected = connected;
    if (self.isViewLoaded) {
        [self.tableView reloadSections:[NSIndexSet indexSetWithIndex:BTSettingsSectionPairing]
                      withRowAnimation:UITableViewRowAnimationNone];
    }
}

- (void)updateDiagnosticsWithConnection:(NSString *)connectionText
                               pcmStats:(NSDictionary *)pcmStats
                          sessionStatus:(NSDictionary *)sessionStatus {
    (void)sessionStatus;
    _connectionText = connectionText.length ? [connectionText copy] : _connectionText;
    NSInteger frames = [pcmStats[@"framesPlayed"] integerValue];
    NSInteger drops = [pcmStats[@"underruns"] integerValue];
    NSString *route = [pcmStats[@"routeName"] isKindOfClass:NSString.class] ? pcmStats[@"routeName"] : @"Default Output";
    _audioSummary = [NSString stringWithFormat:@"%@ · %ld frames · %ld drops", route, (long)frames, (long)drops];
    if (self.isViewLoaded) {
        [self.tableView reloadData];
    }
}

- (void)setFocusPolicy:(NSString *)policy qualityCap:(NSString *)quality keepAwake:(BOOL)keepAwake {
    _focusPolicy = policy.length ? [policy copy] : @"Auto";
    _qualityCap = quality.length ? [quality copy] : @"auto";
    _keepAwake = keepAwake;
    if (self.isViewLoaded) {
        [self.tableView reloadSections:[NSIndexSet indexSetWithIndex:BTSettingsSectionPlayback]
                      withRowAnimation:UITableViewRowAnimationNone];
    }
}

- (void)showCacheFeedback:(NSString *)text {
    _cacheFooter = text.length ? [text copy] : @"Cache cleared.";
    if (self.isViewLoaded) {
        [self.tableView reloadSections:[NSIndexSet indexSetWithIndex:BTSettingsSectionDiagnostics]
                      withRowAnimation:UITableViewRowAnimationNone];
    }
}

- (void)updateMeshStatus:(NSDictionary *)snapshot {
    if (![snapshot isKindOfClass:NSDictionary.class]) return;
    _hidActive = [snapshot[@"hidAvailable"] boolValue] && [snapshot[@"tweakConnected"] boolValue];
    NSString *summary = [snapshot[@"hidSummary"] isKindOfClass:NSString.class] ? snapshot[@"hidSummary"] : nil;
    if (summary.length) _hidSummary = [summary copy];
    NSString *lastSum = [snapshot[@"lastReceivedSummary"] isKindOfClass:NSString.class] ? snapshot[@"lastReceivedSummary"] : nil;
    _lastDropSummary = lastSum.length ? [lastSum copy] : @"None yet";
    NSString *lastPath = [snapshot[@"lastReceivedPath"] isKindOfClass:NSString.class] ? snapshot[@"lastReceivedPath"] : @"";
    _lastDropPath = [lastPath copy];
    NSString *statusMsg = [snapshot[@"statusMessage"] isKindOfClass:NSString.class] ? snapshot[@"statusMessage"] : nil;
    if (statusMsg.length) _dropStatusMessage = [statusMsg copy];
    if (self.isViewLoaded) {
        [self.tableView reloadSections:[NSIndexSet indexSetWithIndex:BTSettingsSectionMeshKvm]
                      withRowAnimation:UITableViewRowAnimationNone];
    }
}

#pragma mark - UITableViewDataSource

- (NSInteger)numberOfSectionsInTableView:(UITableView *)tableView {
    (void)tableView;
    return BTSettingsSectionCount;
}

- (NSInteger)tableView:(UITableView *)tableView numberOfRowsInSection:(NSInteger)section {
    (void)tableView;
    switch ((BTSettingsSection)section) {
        case BTSettingsSectionPairing: return 3;
        case BTSettingsSectionMeshKvm:
#if defined(BT_BUILD_ROOTED) && BT_BUILD_ROOTED
            return 4;
#else
            return 3;
#endif
        case BTSettingsSectionPlayback: return 4;
        case BTSettingsSectionDiagnostics: return 3;
        case BTSettingsSectionAbout: return 1;
        default: return 0;
    }
}

- (nullable NSString *)tableView:(UITableView *)tableView titleForHeaderInSection:(NSInteger)section {
    (void)tableView;
    switch ((BTSettingsSection)section) {
        case BTSettingsSectionPairing: return @"Pairing & Connection";
        case BTSettingsSectionMeshKvm: return @"Mesh KVM & File Drop";
        case BTSettingsSectionPlayback: return @"Playback";
        case BTSettingsSectionDiagnostics: return @"Audio & Storage";
        case BTSettingsSectionAbout: return @"About";
        default: return nil;
    }
}

- (nullable NSString *)tableView:(UITableView *)tableView titleForFooterInSection:(NSInteger)section {
    (void)tableView;
    if (section == BTSettingsSectionPairing) {
        return @"Open BackThread on Windows → Devices → Pair iPhone (QR), or plug in a trusted Apple USB cable.";
    }
    if (section == BTSettingsSectionMeshKvm) {
        return _dropStatusMessage;
    }
    if (section == BTSettingsSectionDiagnostics) {
        return _cacheFooter;
    }
    return nil;
}

- (UITableViewCell *)tableView:(UITableView *)tableView cellForRowAtIndexPath:(NSIndexPath *)indexPath {
    NSString *reuseId = @"BTSettingsValue1";
    UITableViewCell *cell = [tableView dequeueReusableCellWithIdentifier:reuseId];
    if (!cell) {
        cell = [[UITableViewCell alloc] initWithStyle:UITableViewCellStyleValue1 reuseIdentifier:reuseId];
    }

    cell.backgroundColor = [BTTheme surfaceColor];
    cell.textLabel.textColor = [BTTheme textPrimary];
    cell.detailTextLabel.textColor = [BTTheme textSecondary];
    cell.accessoryType = UITableViewCellAccessoryNone;
    cell.accessoryView = nil;
    cell.selectionStyle = UITableViewCellSelectionStyleDefault;

    switch ((BTSettingsSection)indexPath.section) {
        case BTSettingsSectionPairing: {
            if (indexPath.row == 0) {
                cell.textLabel.text = @"Status";
                cell.detailTextLabel.text = _connectionText;
                cell.detailTextLabel.textColor = _connected ? [BTTheme accentGreen] : [BTTheme textSecondary];
                cell.selectionStyle = UITableViewCellSelectionStyleNone;
            } else if (indexPath.row == 1) {
                cell.textLabel.text = @"Scan Wi-Fi QR Code";
                cell.textLabel.textColor = [BTTheme systemTintColor];
                cell.detailTextLabel.text = nil;
                cell.accessoryType = UITableViewCellAccessoryDisclosureIndicator;
            } else {
                cell.textLabel.text = @"Enter Session Key Manually";
                cell.textLabel.textColor = [BTTheme systemTintColor];
                cell.detailTextLabel.text = nil;
                cell.accessoryType = UITableViewCellAccessoryDisclosureIndicator;
            }
            break;
        }
        case BTSettingsSectionMeshKvm: {
#if defined(BT_BUILD_ROOTED) && BT_BUILD_ROOTED
            if (indexPath.row == 0) {
                cell.textLabel.text = @"HID Tweak";
                cell.detailTextLabel.text = _hidSummary;
                cell.detailTextLabel.textColor = _hidActive ? [BTTheme accentGreen] : [BTTheme accentAmber];
                cell.selectionStyle = UITableViewCellSelectionStyleNone;
                break;
            }
            NSInteger rowOffset = indexPath.row - 1;
#else
            NSInteger rowOffset = indexPath.row;
#endif
            if (rowOffset == 0) {
                cell.textLabel.text = @"Send File to PC/Mac";
                cell.textLabel.textColor = [BTTheme systemTintColor];
                cell.detailTextLabel.text = @"Files / .deb";
                cell.accessoryType = UITableViewCellAccessoryDisclosureIndicator;
            } else if (rowOffset == 1) {
                cell.textLabel.text = @"Send Photo or Video to PC/Mac";
                cell.textLabel.textColor = [BTTheme systemTintColor];
                cell.detailTextLabel.text = @"Camera Roll";
                cell.accessoryType = UITableViewCellAccessoryDisclosureIndicator;
            } else {
                cell.textLabel.text = @"Last Received Drop";
                cell.detailTextLabel.text = _lastDropSummary;
                if (_lastDropPath.length > 0) {
                    cell.accessoryType = UITableViewCellAccessoryDisclosureIndicator;
                } else {
                    cell.selectionStyle = UITableViewCellSelectionStyleNone;
                }
            }
            break;
        }
        case BTSettingsSectionPlayback: {
            if (indexPath.row == 0) {
                cell.textLabel.text = @"Audio Focus";
                cell.detailTextLabel.text = _focusPolicy;
                cell.accessoryType = UITableViewCellAccessoryDisclosureIndicator;
            } else if (indexPath.row == 1) {
                cell.textLabel.text = @"Video Quality Cap";
                cell.detailTextLabel.text = _qualityCap;
                cell.accessoryType = UITableViewCellAccessoryDisclosureIndicator;
            } else if (indexPath.row == 2) {
                cell.textLabel.text = @"Keep Screen Awake";
                cell.detailTextLabel.text = nil;
                cell.selectionStyle = UITableViewCellSelectionStyleNone;
                UISwitch *sw = [UISwitch new];
                sw.on = _keepAwake;
                sw.onTintColor = [BTTheme accentGreen];
                [sw addTarget:self action:@selector(keepAwakeToggled:) forControlEvents:UIControlEventValueChanged];
                cell.accessoryView = sw;
            } else {
                cell.textLabel.text = @"Share Motion & Tactile";
                cell.detailTextLabel.text = nil;
                cell.selectionStyle = UITableViewCellSelectionStyleNone;
                UISwitch *sw = [UISwitch new];
                sw.on = _sensorPodEnabled;
                sw.onTintColor = [BTTheme accentGreen];
                [sw addTarget:self action:@selector(sensorPodToggled:) forControlEvents:UIControlEventValueChanged];
                cell.accessoryView = sw;
            }
            break;
        }
        case BTSettingsSectionDiagnostics: {
            if (indexPath.row == 0) {
                cell.textLabel.text = @"Audio Receiver";
                cell.detailTextLabel.text = _audioSummary;
                cell.selectionStyle = UITableViewCellSelectionStyleNone;
            } else if (indexPath.row == 1) {
                cell.textLabel.text = @"Clear Media Cache";
                cell.textLabel.textColor = [BTTheme systemTintColor];
                cell.detailTextLabel.text = nil;
            } else {
                cell.textLabel.text = @"Clear Notification History";
                cell.textLabel.textColor = [BTTheme accentRed];
                cell.detailTextLabel.text = nil;
            }
            break;
        }
        case BTSettingsSectionAbout: {
            NSString *ver = [NSBundle.mainBundle.infoDictionary objectForKey:@"CFBundleShortVersionString"] ?: @"0.3.15";
            cell.textLabel.text = @"BackThread Companion";
#if defined(BT_BUILD_ROOTED) && BT_BUILD_ROOTED
            cell.detailTextLabel.text = [NSString stringWithFormat:@"v%@ - ROOTED MODULES (SSH-ONLY)", ver];
#else
            cell.detailTextLabel.text = [NSString stringWithFormat:@"v%@ - STOCK (Public APIs)", ver];
#endif
            cell.selectionStyle = UITableViewCellSelectionStyleNone;
            break;
        }
        default:
            break;
    }

    return cell;
}

#pragma mark - UITableViewDelegate

- (void)tableView:(UITableView *)tableView didSelectRowAtIndexPath:(NSIndexPath *)indexPath {
    [tableView deselectRowAtIndexPath:indexPath animated:YES];
    UITableViewCell *sourceCell = [tableView cellForRowAtIndexPath:indexPath];

    switch ((BTSettingsSection)indexPath.section) {
        case BTSettingsSectionPairing:
            if (indexPath.row == 1 && self.onScanQrTapped) self.onScanQrTapped();
            else if (indexPath.row == 2 && self.onEnterKeyTapped) self.onEnterKeyTapped();
            break;
        case BTSettingsSectionMeshKvm: {
#if defined(BT_BUILD_ROOTED) && BT_BUILD_ROOTED
            if (indexPath.row == 0) break;
            NSInteger rowOffset = indexPath.row - 1;
#else
            NSInteger rowOffset = indexPath.row;
#endif
            if (rowOffset == 0 && self.onSendFileTapped) self.onSendFileTapped();
            else if (rowOffset == 1 && self.onSendPhotoTapped) self.onSendPhotoTapped();
            else if (rowOffset == 2 && _lastDropPath.length > 0 && self.onOpenLastDropTapped) self.onOpenLastDropTapped();
            break;
        }
        case BTSettingsSectionPlayback:
            if (indexPath.row == 0) [self presentFocusPolicySheetFromView:sourceCell];
            else if (indexPath.row == 1) [self presentQualityCapSheetFromView:sourceCell];
            break;
        case BTSettingsSectionDiagnostics:
            if (indexPath.row == 1) {
                if (self.onClearCacheTapped) self.onClearCacheTapped();
                [self showCacheFeedback:@"Media cache cleared."];
            } else if (indexPath.row == 2) {
                if (self.onClearHistoryTapped) self.onClearHistoryTapped();
                [self showCacheFeedback:@"Notification history cleared."];
            }
            break;
        default:
            break;
    }
}

#pragma mark - Actions

- (void)keepAwakeToggled:(UISwitch *)sender {
    _keepAwake = sender.on;
    if (self.onKeepAwakeChanged) self.onKeepAwakeChanged(sender.on);
}

- (void)sensorPodToggled:(UISwitch *)sender {
    _sensorPodEnabled = sender.on;
    if (self.onSensorPodChanged) self.onSensorPodChanged(sender.on);
}

- (void)presentFocusPolicySheetFromView:(nullable UIView *)anchor {
    UIAlertController *sheet = [UIAlertController alertControllerWithTitle:@"Audio Focus"
                                                                   message:@"Choose how iPhone balances Windows PCM audio with video playback."
                                                            preferredStyle:UIAlertControllerStyleActionSheet];
    NSArray<NSString *> *policies = @[@"Auto", @"DuckVideo", @"KeepVideoMuteAudio", @"LivePcmOnly", @"IndependentOnly"];
    __weak typeof(self) weakSelf = self;
    for (NSString *policy in policies) {
        [sheet addAction:[UIAlertAction actionWithTitle:policy style:UIAlertActionStyleDefault handler:^(UIAlertAction *a) {
            (void)a;
            BTSettingsTableViewController *strong = weakSelf;
            if (!strong) return;
            strong->_focusPolicy = [policy copy];
            [strong.tableView reloadSections:[NSIndexSet indexSetWithIndex:BTSettingsSectionPlayback]
                            withRowAnimation:UITableViewRowAnimationNone];
            if (strong.onFocusPolicySelected) strong.onFocusPolicySelected(policy);
        }]];
    }
    [sheet addAction:[UIAlertAction actionWithTitle:@"Cancel" style:UIAlertActionStyleCancel handler:nil]];
    if (sheet.popoverPresentationController && anchor) {
        sheet.popoverPresentationController.sourceView = anchor;
        sheet.popoverPresentationController.sourceRect = anchor.bounds;
    }
    [self presentViewController:sheet animated:YES completion:nil];
}

- (void)presentQualityCapSheetFromView:(nullable UIView *)anchor {
    UIAlertController *sheet = [UIAlertController alertControllerWithTitle:@"Video Quality Cap"
                                                                   message:@"Maximum preferred stream resolution for External PiP."
                                                            preferredStyle:UIAlertControllerStyleActionSheet];
    NSArray<NSString *> *caps = @[@"auto", @"720p", @"480p", @"audio-only"];
    __weak typeof(self) weakSelf = self;
    for (NSString *cap in caps) {
        [sheet addAction:[UIAlertAction actionWithTitle:cap style:UIAlertActionStyleDefault handler:^(UIAlertAction *a) {
            (void)a;
            BTSettingsTableViewController *strong = weakSelf;
            if (!strong) return;
            strong->_qualityCap = [cap copy];
            [strong.tableView reloadSections:[NSIndexSet indexSetWithIndex:BTSettingsSectionPlayback]
                            withRowAnimation:UITableViewRowAnimationNone];
            if (strong.onQualityCapSelected) strong.onQualityCapSelected(cap);
        }]];
    }
    [sheet addAction:[UIAlertAction actionWithTitle:@"Cancel" style:UIAlertActionStyleCancel handler:nil]];
    if (sheet.popoverPresentationController && anchor) {
        sheet.popoverPresentationController.sourceView = anchor;
        sheet.popoverPresentationController.sourceRect = anchor.bounds;
    }
    [self presentViewController:sheet animated:YES completion:nil];
}

@end
