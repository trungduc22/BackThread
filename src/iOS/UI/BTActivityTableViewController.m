#import "BTActivityTableViewController.h"
#import "BTTheme.h"
#if BT_BUILD_ROOTED
#import "../CronDaemon/BTCronCore.h"
#endif

typedef NS_ENUM(NSInteger, BTActivitySection) {
    BTActivitySectionWorker = 0,
#if BT_BUILD_ROOTED
    BTActivitySectionCron = 1,
    BTActivitySectionNotifications = 2,
    BTActivitySectionCount = 3
#else
    BTActivitySectionNotifications = 1,
    BTActivitySectionCount = 2
#endif
};

@implementation BTActivityTableViewController {
    NSDictionary *_latestJob;
    BOOL _memoryPressure;
    NSDictionary *_bufferedStatus;
    NSArray<NSDictionary *> *_events;
#if BT_BUILD_ROOTED
    BTCronCore *_cronCore;
    NSArray<NSDictionary *> *_cronSchedules;
    NSArray<NSDictionary *> *_cronLogs;
#endif
}

- (instancetype)initWithNativeStyle {
    UITableViewStyle style = UITableViewStyleGrouped;
#if defined(__IPHONE_13_0) && __IPHONE_OS_VERSION_MAX_ALLOWED >= __IPHONE_13_0
    if (@available(iOS 13.0, *)) {
        style = UITableViewStyleInsetGrouped;
    }
#endif
    if ((self = [super initWithStyle:style])) {
        self.title = @"Activity";
        _events = @[];
        _bufferedStatus = @{};
#if BT_BUILD_ROOTED
        _cronCore = [[BTCronCore alloc] init];
        _cronSchedules = @[];
        _cronLogs = @[];
#endif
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

    self.navigationItem.rightBarButtonItem = [[UIBarButtonItem alloc] initWithTitle:@"Clear"
                                                                              style:UIBarButtonItemStylePlain
                                                                             target:self
                                                                             action:@selector(clearTapped)];
}

- (void)viewWillAppear:(BOOL)animated {
    [super viewWillAppear:animated];
    [self refreshCronStateAsync];
}

- (void)refreshCronStateAsync {
#if BT_BUILD_ROOTED
    BTCronCore *cron = _cronCore;
    __weak typeof(self) weakSelf = self;
    dispatch_async(dispatch_get_global_queue(QOS_CLASS_UTILITY, 0), ^{
        NSArray<NSDictionary *> *scheds = [cron loadSchedules] ?: @[];
        NSArray<NSDictionary *> *logs = [cron loadLogsWithLimit:6] ?: @[];
        dispatch_async(dispatch_get_main_queue(), ^{
            BTActivityTableViewController *strong = weakSelf;
            if (!strong) return;
            strong->_cronSchedules = scheds;
            strong->_cronLogs = logs;
            if (strong.isViewLoaded) {
                [strong.tableView reloadData];
            }
        });
    });
#endif
}

- (void)clearTapped {
    if (self.onClearHistoryTapped) {
        self.onClearHistoryTapped();
    }
}

- (void)updateWithJob:(nullable NSDictionary *)job
       memoryPressure:(BOOL)memoryPressure
       bufferedStatus:(NSDictionary *)bufferedStatus
               events:(NSArray<NSDictionary *> *)events {
    _latestJob = job ?: @{};
    _memoryPressure = memoryPressure;
    _bufferedStatus = bufferedStatus ?: @{};
    _events = events ?: @[];
    self.navigationItem.rightBarButtonItem.enabled = (_events.count > 0);
    [self refreshCronStateAsync];
    if (self.isViewLoaded) {
        [self.tableView reloadData];
    }
}

- (BOOL)hasActiveJob {
    NSString *jobId = [_latestJob[@"jobId"] isKindOfClass:NSString.class] ? _latestJob[@"jobId"] : @"";
    NSString *status = [_latestJob[@"status"] isKindOfClass:NSString.class] ? _latestJob[@"status"] : @"";
    return jobId.length > 0 && ([status isEqualToString:@"running"] || [status isEqualToString:@"queued"]);
}

#pragma mark - UITableViewDataSource

- (NSInteger)numberOfSectionsInTableView:(UITableView *)tableView {
    (void)tableView;
    return BTActivitySectionCount;
}

- (NSInteger)tableView:(UITableView *)tableView numberOfRowsInSection:(NSInteger)section {
    (void)tableView;
    if (section == BTActivitySectionWorker) {
        return [self hasActiveJob] ? 2 : 1;
    }
#if BT_BUILD_ROOTED
    if (section == BTActivitySectionCron) {
        return MAX((NSInteger)1, (NSInteger)(_cronSchedules.count + MIN((NSUInteger)3, _cronLogs.count)));
    }
#endif
    return MAX((NSInteger)1, (NSInteger)_events.count);
}

- (nullable NSString *)tableView:(UITableView *)tableView titleForHeaderInSection:(NSInteger)section {
    (void)tableView;
    if (section == BTActivitySectionWorker) return @"Background Worker";
#if BT_BUILD_ROOTED
    if (section == BTActivitySectionCron) return @"Cron 24/7 (Trên máy)";
#endif
    return @"Recent Notifications";
}

- (UITableViewCell *)tableView:(UITableView *)tableView cellForRowAtIndexPath:(NSIndexPath *)indexPath {
    NSString *reuseId = @"BTActivitySubtitle";
    UITableViewCell *cell = [tableView dequeueReusableCellWithIdentifier:reuseId];
    if (!cell) {
        cell = [[UITableViewCell alloc] initWithStyle:UITableViewCellStyleSubtitle reuseIdentifier:reuseId];
    }

    cell.backgroundColor = [BTTheme surfaceColor];
    cell.textLabel.textColor = [BTTheme textPrimary];
    cell.detailTextLabel.textColor = [BTTheme textSecondary];
    cell.accessoryType = UITableViewCellAccessoryNone;
    cell.selectionStyle = UITableViewCellSelectionStyleDefault;

    if (indexPath.section == BTActivitySectionWorker) {
        if (indexPath.row == 0) {
            NSString *kind = [_latestJob[@"kind"] isKindOfClass:NSString.class] ? _latestJob[@"kind"] : @"Idle";
            NSString *status = [_latestJob[@"status"] isKindOfClass:NSString.class] ? _latestJob[@"status"] : @"Ready";
            double pct = [_latestJob[@"progress"] doubleValue] * 100.0;
            NSString *streamId = [_bufferedStatus[@"streamId"] isKindOfClass:NSString.class] ? _bufferedStatus[@"streamId"] : @"";
            NSString *bufDesc = streamId.length
                ? [NSString stringWithFormat:@"Buffered stream: %@ (%@ bytes)", streamId, _bufferedStatus[@"receivedBytes"] ?: @0]
                : (_memoryPressure ? @"Low-memory guard active" : @"No active buffered handoff");
            cell.textLabel.text = [self hasActiveJob]
                ? [NSString stringWithFormat:@"%@ · %@ (%.0f%%)", kind, status, pct]
                : @"Worker Ready";
            cell.detailTextLabel.text = bufDesc;
            cell.selectionStyle = UITableViewCellSelectionStyleNone;
        } else {
            cell.textLabel.text = @"Cancel Active Job";
            cell.textLabel.textColor = [BTTheme accentRed];
            cell.detailTextLabel.text = nil;
        }
        return cell;
    }

#if BT_BUILD_ROOTED
    if (indexPath.section == BTActivitySectionCron) {
        if (_cronSchedules.count == 0 && _cronLogs.count == 0) {
            cell.textLabel.text = @"Chưa có lịch Cron nào";
            cell.textLabel.textColor = [BTTheme textSecondary];
            cell.detailTextLabel.text = @"Tạo & đồng bộ từ tab Workers & Cron trên Windows để chạy 24/7.";
            cell.selectionStyle = UITableViewCellSelectionStyleNone;
            return cell;
        }
        NSUInteger row = (NSUInteger)indexPath.row;
        if (row < _cronSchedules.count) {
            NSDictionary *job = _cronSchedules[row];
            BOOL enabled = ![job[@"enabled"] respondsToSelector:@selector(boolValue)] || [job[@"enabled"] boolValue];
            NSString *name = [job[@"name"] isKindOfClass:NSString.class] ? job[@"name"] : @"Cron Job";
            NSString *kind = [job[@"scheduleKind"] isKindOfClass:NSString.class] ? job[@"scheduleKind"] : @"interval";
            NSString *detail = [kind isEqualToString:@"interval"]
                ? [NSString stringWithFormat:@"Mỗi %@ phút · %@", job[@"intervalMinutes"] ?: @60, job[@"shellCommand"] ?: @""]
                : [NSString stringWithFormat:@"%@ %@ · %@", kind, job[@"timeOfDay"] ?: @"03:00", job[@"shellCommand"] ?: @""];
            cell.textLabel.text = [NSString stringWithFormat:@"%@ %@", enabled ? @"●" : @"○", name];
            cell.textLabel.textColor = enabled ? [BTTheme textPrimary] : [BTTheme textSecondary];
            cell.detailTextLabel.text = detail;
            cell.selectionStyle = UITableViewCellSelectionStyleNone;
        } else {
            NSUInteger logIdx = row - _cronSchedules.count;
            NSDictionary *log = (logIdx < _cronLogs.count) ? _cronLogs[logIdx] : @{};
            NSInteger code = [log[@"exitCode"] integerValue];
            NSString *name = [log[@"jobName"] isKindOfClass:NSString.class] ? log[@"jobName"] : @"Cron";
            NSString *when = [log[@"finishedAtUtc"] isKindOfClass:NSString.class] ? log[@"finishedAtUtc"] : @"";
            NSString *outText = [log[@"stdout"] isKindOfClass:NSString.class] ? log[@"stdout"] : @"";
            cell.textLabel.text = [NSString stringWithFormat:@"%@ Log: %@ (exit %ld)", code == 0 ? @"✓" : @"✗", name, (long)code];
            cell.textLabel.textColor = (code == 0) ? [BTTheme accentTeal] : [BTTheme accentRed];
            cell.detailTextLabel.text = outText.length ? [NSString stringWithFormat:@"%@ · %@", when, outText] : when;
            cell.selectionStyle = UITableViewCellSelectionStyleNone;
        }
        return cell;
    }
#endif

    if (_events.count == 0) {
        cell.textLabel.text = @"No recent notifications";
        cell.textLabel.textColor = [BTTheme textSecondary];
        cell.detailTextLabel.text = @"Windows desktop alerts synced to this iPhone will appear here.";
        cell.selectionStyle = UITableViewCellSelectionStyleNone;
        return cell;
    }

    NSUInteger revIdx = _events.count - 1 - (NSUInteger)indexPath.row;
    NSDictionary *ev = _events[revIdx];
    NSString *app = [ev[@"appName"] isKindOfClass:NSString.class]
        ? ev[@"appName"]
        : ([ev[@"source"] isKindOfClass:NSString.class] ? ev[@"source"] : @"Windows");
    NSString *title = [ev[@"title"] isKindOfClass:NSString.class] ? ev[@"title"] : @"Notification";
    NSString *body = [ev[@"body"] isKindOfClass:NSString.class] ? ev[@"body"] : @"";
    BOOL isRead = [ev[@"read"] boolValue];

    cell.textLabel.text = [NSString stringWithFormat:@"%@ · %@", app, title];
    cell.textLabel.textColor = isRead ? [BTTheme textSecondary] : [BTTheme textPrimary];
    cell.detailTextLabel.text = body;
    cell.accessoryType = UITableViewCellAccessoryDisclosureIndicator;
    return cell;
}

- (BOOL)tableView:(UITableView *)tableView canEditRowAtIndexPath:(NSIndexPath *)indexPath {
    (void)tableView;
    return indexPath.section == BTActivitySectionNotifications && _events.count > 0;
}

- (void)tableView:(UITableView *)tableView commitEditingStyle:(UITableViewCellEditingStyle)editingStyle forRowAtIndexPath:(NSIndexPath *)indexPath {
    (void)tableView;
    if (editingStyle != UITableViewCellEditingStyleDelete || indexPath.section != BTActivitySectionNotifications || _events.count == 0) {
        return;
    }
    NSUInteger revIdx = _events.count - 1 - (NSUInteger)indexPath.row;
    NSDictionary *ev = _events[revIdx];
    NSString *eid = [ev[@"id"] isKindOfClass:NSString.class] ? ev[@"id"] : @"";
    if (eid.length && self.onDeleteEventTapped) {
        self.onDeleteEventTapped(eid);
    }
}

#pragma mark - UITableViewDelegate

- (void)tableView:(UITableView *)tableView didSelectRowAtIndexPath:(NSIndexPath *)indexPath {
    [tableView deselectRowAtIndexPath:indexPath animated:YES];
    if (indexPath.section == BTActivitySectionWorker) {
        if (indexPath.row == 1 && [self hasActiveJob] && self.onCancelJobTapped) {
            NSString *jobId = [_latestJob[@"jobId"] isKindOfClass:NSString.class] ? _latestJob[@"jobId"] : @"";
            if (jobId.length) self.onCancelJobTapped(jobId);
        }
        return;
    }

    if (indexPath.section == BTActivitySectionNotifications && _events.count > 0) {
        NSUInteger revIdx = _events.count - 1 - (NSUInteger)indexPath.row;
        if (self.onReplayEventTapped) {
            self.onReplayEventTapped(_events[revIdx]);
        }
    }
}

@end
