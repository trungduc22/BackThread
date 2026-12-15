#import <CoreFoundation/CoreFoundation.h>
#import <CoreGraphics/CoreGraphics.h>
#import <QuartzCore/QuartzCore.h>
#import <UIKit/UIKit.h>

#include <dlfcn.h>
#include <errno.h>
#include <fcntl.h>
#include <mach/mach_time.h>
#include <netinet/in.h>
#include <netinet/tcp.h>
#include <objc/message.h>
#include <pthread.h>
#include <stdatomic.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/un.h>
#include <unistd.h>

#include "BackThreadHIDProtocol.h"

#if defined(__LP64__)
typedef double BTHIDFloat;
#else
typedef float BTHIDFloat;
#endif

typedef CFTypeRef (*bt_IOHIDEventSystemClientCreate_fn)(CFAllocatorRef allocator);
typedef void (*bt_IOHIDEventSystemClientDispatchEvent_fn)(CFTypeRef client, CFTypeRef event);
typedef void (*bt_IOHIDEventSetIntegerValue_fn)(CFTypeRef event, uint32_t field, int32_t value);
typedef void (*bt_IOHIDEventSetSenderID_fn)(CFTypeRef event, uint64_t senderID);
typedef void (*bt_IOHIDEventAppendEvent_fn)(CFTypeRef parent, CFTypeRef child);
typedef CFTypeRef (*bt_IOHIDEventCreateDigitizerEvent_fn)(
    CFAllocatorRef allocator,
    uint64_t timeStamp,
    uint32_t transducerType,
    uint32_t index,
    uint32_t identity,
    uint32_t eventMask,
    uint32_t buttonMask,
    BTHIDFloat x,
    BTHIDFloat y,
    BTHIDFloat z,
    BTHIDFloat tipPressure,
    BTHIDFloat twist,
    Boolean range,
    Boolean touch,
    uint32_t options);
typedef CFTypeRef (*bt_IOHIDEventCreateDigitizerFingerEvent_fn)(
    CFAllocatorRef allocator,
    uint64_t timeStamp,
    uint32_t index,
    uint32_t identity,
    uint32_t eventMask,
    BTHIDFloat x,
    BTHIDFloat y,
    BTHIDFloat z,
    BTHIDFloat tipPressure,
    BTHIDFloat twist,
    Boolean range,
    Boolean touch,
    uint32_t options);
typedef CFTypeRef (*bt_IOHIDEventCreateKeyboardEvent_fn)(
    CFAllocatorRef allocator,
    uint64_t timeStamp,
    uint32_t usagePage,
    uint32_t usage,
    Boolean down,
    uint32_t options);
typedef CFArrayRef (*bt_IOHIDEventSystemClientCopyServices_fn)(CFTypeRef client);
typedef Boolean (*bt_IOHIDServiceClientConformsTo_fn)(CFTypeRef service, uint32_t usagePage, uint32_t usage);
typedef CFTypeRef (*bt_IOHIDServiceClientGetRegistryID_fn)(CFTypeRef service);
typedef uint64_t (*bt_IOHIDEventGetSenderID_fn)(CFTypeRef event);
typedef uint32_t (*bt_IOHIDEventGetType_fn)(CFTypeRef event);
typedef void (*bt_IOHIDEventSystemClientRegisterEventCallback_fn)(CFTypeRef client, void *callback, void *target, void *refcon);
typedef void (*bt_IOHIDEventSystemClientScheduleWithRunLoop_fn)(CFTypeRef client, CFRunLoopRef runloop, CFStringRef mode);

static const uint32_t kBTHIDFieldIsBuiltIn = 0x00000004u;
static const uint32_t kBTHIDFieldDigitizerIsDisplayIntegrated = 0x000B0019u;
static const uint32_t kBTHIDDigitizerEventRange = 1u << 0;
static const uint32_t kBTHIDDigitizerEventTouch = 1u << 1;
static const uint32_t kBTHIDDigitizerEventPosition = 1u << 2;
static const uint32_t kBTHIDEventTypeDigitizer = 11u;

static const uint32_t kBTHIDUsagePageKeyboard = 0x07u;
static const uint32_t kBTHIDUsagePageConsumer = 0x0Cu;
static const uint32_t kBTHIDUsageConsumerMenu = 0x40u; /* Home */
static const uint32_t kBTHIDUsageKeyV = 0x19u;
static const uint32_t kBTHIDUsageLeftGui = 0xE3u;

@interface BTHIDOverlayRootVC : UIViewController
@end

@implementation BTHIDOverlayRootVC
- (UIInterfaceOrientationMask)supportedInterfaceOrientations { return UIInterfaceOrientationMaskAll; }
@end

@interface BTHIDOverlayWindow : UIWindow
@end

@implementation BTHIDOverlayWindow
- (BOOL)_ignoresHitTest { return YES; }
@end

@interface BTHIDController : NSObject
+ (instancetype)shared;
- (void)start;
@end

@implementation BTHIDController {
    dispatch_queue_t _ipcQueue;
    dispatch_queue_t _tcpQueue;
    dispatch_queue_t _hidQueue;
    dispatch_source_t _autoHideTimer;
    dispatch_source_t _watchdogTimer;

    int _listenFd;
    int _tcpListenFd;
    int _clientFd;
    pthread_mutex_t _clientLock;
    pthread_mutex_t _overlayLock;

    void *_ioKitHandle;
    CFTypeRef _hidClient;
    CFTypeRef _monitorClient;
    bt_IOHIDEventSystemClientCreate_fn _fnCreateClient;
    bt_IOHIDEventSystemClientDispatchEvent_fn _fnDispatchEvent;
    bt_IOHIDEventSetIntegerValue_fn _fnSetIntValue;
    bt_IOHIDEventSetSenderID_fn _fnSetSenderID;
    bt_IOHIDEventAppendEvent_fn _fnAppendEvent;
    bt_IOHIDEventCreateDigitizerEvent_fn _fnCreateDigitizerEvent;
    bt_IOHIDEventCreateDigitizerFingerEvent_fn _fnCreateFingerEvent;
    bt_IOHIDEventCreateKeyboardEvent_fn _fnCreateKeyboardEvent;
    bt_IOHIDEventSystemClientCopyServices_fn _fnCopyServices;
    bt_IOHIDServiceClientConformsTo_fn _fnServiceConformsTo;
    bt_IOHIDServiceClientGetRegistryID_fn _fnServiceGetRegistryID;
    bt_IOHIDEventGetSenderID_fn _fnGetSenderID;
    bt_IOHIDEventGetType_fn _fnGetEventType;
    bt_IOHIDEventSystemClientRegisterEventCallback_fn _fnRegisterCallback;
    bt_IOHIDEventSystemClientScheduleWithRunLoop_fn _fnScheduleRunLoop;
    atomic_uint_fast64_t _digitizerSenderID;
    BOOL _hidAvailable;

    UIWindow *_overlayWindow;
    UIView *_cursorView;
    UIView *_rippleView;
    UILabel *_pillLabel;

    CGFloat _cursorX;
    CGFloat _cursorY;
    CGSize _logicalSize;
    UIInterfaceOrientation _orientation;
    BOOL _cursorVisible;
    BOOL _leftButtonDown;
    BOOL _pillVisible;
    uint32_t _activeEdgesMask;
    uint16_t _rightClickMode;
    uint32_t _heldModifierHidMask;
    uint64_t _lastPacketNs;
    uint64_t _edgeEnterNs;
    CGFloat _edgeOverscroll;
    int _overscrollEdge;

    atomic_bool _overlayUpdatePending;
    BOOL _snapVisible;
    BOOL _snapPressed;
    BOOL _snapRipple;
    CGFloat _snapX;
    CGFloat _snapY;
    uint64_t _lastAutoHideResetNs;
}

+ (instancetype)shared {
    static BTHIDController *instance = nil;
    static dispatch_once_t onceToken;
    dispatch_once(&onceToken, ^{
        instance = [BTHIDController new];
    });
    return instance;
}

- (instancetype)init {
    if ((self = [super init])) {
        _ipcQueue = dispatch_queue_create("app.backthread.hid.ipc", DISPATCH_QUEUE_SERIAL);
        _tcpQueue = dispatch_queue_create("app.backthread.hid.tcp", DISPATCH_QUEUE_SERIAL);
        _hidQueue = dispatch_queue_create("app.backthread.hid.dispatch", DISPATCH_QUEUE_SERIAL);
        _listenFd = -1;
        _tcpListenFd = -1;
        _clientFd = -1;
        pthread_mutex_init(&_clientLock, NULL);
        pthread_mutex_init(&_overlayLock, NULL);
        atomic_init(&_overlayUpdatePending, false);
        atomic_init(&_digitizerSenderID, 0x8000000817319372ULL);
        _overscrollEdge = -1;
        _cursorX = 180.0;
        _cursorY = 300.0;
        _logicalSize = CGSizeMake(375.0, 667.0);
        _orientation = UIInterfaceOrientationPortrait;
    }
    return self;
}

- (void)dealloc {
    if (_listenFd >= 0) {
        close(_listenFd);
        _listenFd = -1;
    }
    if (_tcpListenFd >= 0) {
        close(_tcpListenFd);
        _tcpListenFd = -1;
    }
    pthread_mutex_destroy(&_clientLock);
    pthread_mutex_destroy(&_overlayLock);
}

- (void)start {
    [self resolveHidSymbols];
    [[NSNotificationCenter defaultCenter] addObserverForName:UIApplicationDidFinishLaunchingNotification
                                                      object:nil
                                                       queue:[NSOperationQueue mainQueue]
                                                  usingBlock:^(__unused NSNotification *note) {
        [self ensureOverlayWindow];
        [self refreshScreenGeometryOnMain];
    }];
#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Wdeprecated-declarations"
    [[NSNotificationCenter defaultCenter] addObserverForName:UIApplicationDidChangeStatusBarOrientationNotification
                                                      object:nil
                                                       queue:[NSOperationQueue mainQueue]
                                                  usingBlock:^(__unused NSNotification *note) {
        [self refreshScreenGeometryOnMain];
    }];
#pragma clang diagnostic pop
    [self startWatchdogTimer];
    dispatch_async(_ipcQueue, ^{
        [self runSocketServer];
    });
    dispatch_async(_tcpQueue, ^{
        [self runTcpServer];
    });
}

static void bt_hid_passive_callback(void *target, void *refcon, CFTypeRef service, CFTypeRef event) {
    (void)refcon; (void)service;
    if (!target || !event) return;
    BTHIDController *self = (__bridge BTHIDController *)target;
    if (self->_fnGetEventType && self->_fnGetSenderID &&
        self->_fnGetEventType(event) == kBTHIDEventTypeDigitizer) {
        uint64_t sid = self->_fnGetSenderID(event);
        if (sid != 0ULL && sid != 0x8000000817319372ULL) {
            atomic_store(&self->_digitizerSenderID, sid);
        }
    }
}

- (void)resolveHidSymbols {
    _ioKitHandle = dlopen("/System/Library/Frameworks/IOKit.framework/IOKit", RTLD_LAZY);
    if (_ioKitHandle) {
        _fnCreateClient = (bt_IOHIDEventSystemClientCreate_fn)dlsym(_ioKitHandle, "IOHIDEventSystemClientCreate");
        _fnDispatchEvent = (bt_IOHIDEventSystemClientDispatchEvent_fn)dlsym(_ioKitHandle, "IOHIDEventSystemClientDispatchEvent");
        _fnSetIntValue = (bt_IOHIDEventSetIntegerValue_fn)dlsym(_ioKitHandle, "IOHIDEventSetIntegerValue");
        _fnSetSenderID = (bt_IOHIDEventSetSenderID_fn)dlsym(_ioKitHandle, "IOHIDEventSetSenderID");
        _fnAppendEvent = (bt_IOHIDEventAppendEvent_fn)dlsym(_ioKitHandle, "IOHIDEventAppendEvent");
        _fnCreateDigitizerEvent = (bt_IOHIDEventCreateDigitizerEvent_fn)dlsym(_ioKitHandle, "IOHIDEventCreateDigitizerEvent");
        _fnCreateFingerEvent = (bt_IOHIDEventCreateDigitizerFingerEvent_fn)dlsym(_ioKitHandle, "IOHIDEventCreateDigitizerFingerEvent");
        _fnCreateKeyboardEvent = (bt_IOHIDEventCreateKeyboardEvent_fn)dlsym(_ioKitHandle, "IOHIDEventCreateKeyboardEvent");
        _fnCopyServices = (bt_IOHIDEventSystemClientCopyServices_fn)dlsym(_ioKitHandle, "IOHIDEventSystemClientCopyServices");
        _fnServiceConformsTo = (bt_IOHIDServiceClientConformsTo_fn)dlsym(_ioKitHandle, "IOHIDServiceClientConformsTo");
        _fnServiceGetRegistryID = (bt_IOHIDServiceClientGetRegistryID_fn)dlsym(_ioKitHandle, "IOHIDServiceClientGetRegistryID");
        _fnGetSenderID = (bt_IOHIDEventGetSenderID_fn)dlsym(_ioKitHandle, "IOHIDEventGetSenderID");
        _fnGetEventType = (bt_IOHIDEventGetType_fn)dlsym(_ioKitHandle, "IOHIDEventGetType");
        _fnRegisterCallback = (bt_IOHIDEventSystemClientRegisterEventCallback_fn)dlsym(_ioKitHandle, "IOHIDEventSystemClientRegisterEventCallback");
        _fnScheduleRunLoop = (bt_IOHIDEventSystemClientScheduleWithRunLoop_fn)dlsym(_ioKitHandle, "IOHIDEventSystemClientScheduleWithRunLoop");
    }
    if (_fnCreateClient && _fnDispatchEvent && _fnCreateFingerEvent && _fnCreateKeyboardEvent) {
        _hidClient = _fnCreateClient(kCFAllocatorDefault);
        _hidAvailable = (_hidClient != NULL);
        if (_hidClient && _fnCopyServices && _fnServiceConformsTo && _fnServiceGetRegistryID) {
            CFArrayRef services = _fnCopyServices(_hidClient);
            if (services) {
                CFIndex count = CFArrayGetCount(services);
                for (CFIndex i = 0; i < count; i++) {
                    CFTypeRef svc = CFArrayGetValueAtIndex(services, i);
                    if (!svc) continue;
                    if (_fnServiceConformsTo(svc, 0x0Du /* Digitizer */, 0x04u /* TouchScreen */)) {
                        CFTypeRef regId = _fnServiceGetRegistryID(svc);
                        uint64_t val = 0;
                        if (regId && CFGetTypeID(regId) == CFNumberGetTypeID() &&
                            CFNumberGetValue((CFNumberRef)regId, kCFNumberSInt64Type, &val) && val != 0) {
                            atomic_store(&_digitizerSenderID, val);
                            break;
                        }
                    }
                }
                CFRelease(services);
            }
        }
        if (_fnRegisterCallback && _fnScheduleRunLoop && _fnGetSenderID && _fnGetEventType) {
            _monitorClient = _fnCreateClient(kCFAllocatorDefault);
            if (_monitorClient) {
                _fnScheduleRunLoop(_monitorClient, CFRunLoopGetMain(), kCFRunLoopDefaultMode);
                _fnRegisterCallback(_monitorClient, (void *)bt_hid_passive_callback, (__bridge void *)self, NULL);
            }
        }
    } else {
        _hidAvailable = NO;
    }
}

- (void)ensureOverlayWindow {
    if (_overlayWindow) return;
    UIScreen *screen = [UIScreen mainScreen];
    _overlayWindow = [[BTHIDOverlayWindow alloc] initWithFrame:screen.bounds];
    BTHIDOverlayRootVC *rootVC = [BTHIDOverlayRootVC new];
    rootVC.view.frame = _overlayWindow.bounds;
    rootVC.view.autoresizingMask = UIViewAutoresizingFlexibleWidth | UIViewAutoresizingFlexibleHeight;
    rootVC.view.backgroundColor = [UIColor clearColor];
    rootVC.view.userInteractionEnabled = NO;
    _overlayWindow.rootViewController = rootVC;
    _overlayWindow.windowLevel = 2050.0;
    _overlayWindow.userInteractionEnabled = NO;
    _overlayWindow.backgroundColor = [UIColor clearColor];
    _overlayWindow.hidden = YES;

    _rippleView = [[UIView alloc] initWithFrame:CGRectMake(0, 0, 36, 36)];
    _rippleView.layer.cornerRadius = 18.0;
    _rippleView.layer.borderWidth = 2.0;
    _rippleView.layer.borderColor = [[UIColor colorWithRed:0.25 green:0.75 blue:1.0 alpha:0.9] CGColor];
    _rippleView.alpha = 0.0;
    _rippleView.userInteractionEnabled = NO;
    [rootVC.view addSubview:_rippleView];

    _cursorView = [[UIView alloc] initWithFrame:CGRectMake(0, 0, 22, 22)];
    _cursorView.backgroundColor = [UIColor colorWithWhite:1.0 alpha:0.92];
    _cursorView.layer.cornerRadius = 11.0;
    _cursorView.layer.borderWidth = 2.0;
    _cursorView.layer.borderColor = [[UIColor colorWithWhite:0.08 alpha:0.85] CGColor];
    _cursorView.layer.shadowColor = [[UIColor blackColor] CGColor];
    _cursorView.layer.shadowOpacity = 0.4f;
    _cursorView.layer.shadowOffset = CGSizeMake(0, 1.5);
    _cursorView.layer.shadowRadius = 2.5;
    _cursorView.userInteractionEnabled = NO;
    UIView *centerDot = [[UIView alloc] initWithFrame:CGRectMake(8, 8, 6, 6)];
    centerDot.backgroundColor = [UIColor colorWithRed:0.12 green:0.72 blue:1.0 alpha:1.0];
    centerDot.layer.cornerRadius = 3.0;
    centerDot.userInteractionEnabled = NO;
    [_cursorView addSubview:centerDot];
    [rootVC.view addSubview:_cursorView];

    _pillLabel = [[UILabel alloc] initWithFrame:CGRectZero];
    _pillLabel.backgroundColor = [UIColor colorWithWhite:0.08 alpha:0.86];
    _pillLabel.textColor = [UIColor whiteColor];
    _pillLabel.font = [UIFont systemFontOfSize:12.0 weight:UIFontWeightSemibold];
    _pillLabel.textAlignment = NSTextAlignmentCenter;
    _pillLabel.layer.cornerRadius = 11.0;
    _pillLabel.layer.masksToBounds = YES;
    _pillLabel.layer.borderWidth = 1.0;
    _pillLabel.layer.borderColor = [[UIColor colorWithWhite:1.0 alpha:0.25] CGColor];
    _pillLabel.hidden = YES;
    _pillLabel.userInteractionEnabled = NO;
    [rootVC.view addSubview:_pillLabel];
}

- (void)refreshScreenGeometryOnMain {
    UIScreen *screen = [UIScreen mainScreen];
    CGSize bounds = screen.bounds.size;
    if (bounds.width < 1.0 || bounds.height < 1.0) {
        bounds = CGSizeMake(375.0, 667.0);
    }
    UIInterfaceOrientation orient = UIInterfaceOrientationPortrait;
    UIApplication *app = [UIApplication sharedApplication];
    if (app) {
        SEL activeSel = NSSelectorFromString(@"activeInterfaceOrientation");
        if ([app respondsToSelector:activeSel]) {
            orient = ((UIInterfaceOrientation (*)(id, SEL))objc_msgSend)(app, activeSel);
        }
#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Wdeprecated-declarations"
        if (orient == UIInterfaceOrientationUnknown) {
            orient = app.statusBarOrientation;
        }
#pragma clang diagnostic pop
    }
    if (orient == UIInterfaceOrientationUnknown) {
        orient = UIInterfaceOrientationPortrait;
    }
    _orientation = orient;
    BOOL landscape = UIInterfaceOrientationIsLandscape(orient);
    CGFloat minDim = MIN(bounds.width, bounds.height);
    CGFloat maxDim = MAX(bounds.width, bounds.height);
    _logicalSize = landscape ? CGSizeMake(maxDim, minDim) : CGSizeMake(minDim, maxDim);
    if (_overlayWindow && !CGRectEqualToRect(_overlayWindow.frame, CGRectMake(0, 0, bounds.width, bounds.height))) {
        _overlayWindow.frame = CGRectMake(0, 0, bounds.width, bounds.height);
    }
}

- (CGPoint)physicalNormalizedFromLogicalPoint:(CGPoint)pt {
    CGFloat w = MAX(1.0, _logicalSize.width);
    CGFloat h = MAX(1.0, _logicalSize.height);
    CGFloat nx = MIN(1.0, MAX(0.0, pt.x / w));
    CGFloat ny = MIN(1.0, MAX(0.0, pt.y / h));

    /* BackBoard digitizer coordinates stay in physical portrait space (0..1 x 0..1). */
    switch (_orientation) {
        case UIInterfaceOrientationPortraitUpsideDown:
            return CGPointMake(1.0 - nx, 1.0 - ny);
        case UIInterfaceOrientationLandscapeLeft:
            return CGPointMake(1.0 - ny, nx);
        case UIInterfaceOrientationLandscapeRight:
            return CGPointMake(ny, 1.0 - nx);
        case UIInterfaceOrientationPortrait:
        default:
            return CGPointMake(nx, ny);
    }
}

- (CGPoint)windowPointFromLogicalPoint:(CGPoint)pt {
    if (!_overlayWindow) return pt;
    UIView *container = _overlayWindow.rootViewController ? _overlayWindow.rootViewController.view : _overlayWindow;
    CGSize winSize = container.bounds.size;
    CGFloat nx = MIN(1.0, MAX(0.0, pt.x / MAX(1.0, _logicalSize.width)));
    CGFloat ny = MIN(1.0, MAX(0.0, pt.y / MAX(1.0, _logicalSize.height)));
    if (fabs(winSize.width - _logicalSize.width) < 2.0 && fabs(winSize.height - _logicalSize.height) < 2.0) {
        return CGPointMake(nx * winSize.width, ny * winSize.height);
    }
    CGPoint phys = [self physicalNormalizedFromLogicalPoint:pt];
    return CGPointMake(phys.x * winSize.width, phys.y * winSize.height);
}

- (void)scheduleOverlayUpdateVisible:(BOOL)visible ripple:(BOOL)ripple refreshGeometry:(BOOL)refreshGeo {
    pthread_mutex_lock(&_overlayLock);
    _snapVisible = visible;
    _snapPressed = _leftButtonDown;
    if (ripple) _snapRipple = YES;
    _snapX = _cursorX;
    _snapY = _cursorY;
    pthread_mutex_unlock(&_overlayLock);

    if (!atomic_exchange(&_overlayUpdatePending, true) || refreshGeo) {
        __weak typeof(self) weakSelf = self;
        dispatch_async(dispatch_get_main_queue(), ^{
            BTHIDController *strong = weakSelf;
            if (!strong) return;
            atomic_store(&strong->_overlayUpdatePending, false);
            if (refreshGeo) {
                [strong refreshScreenGeometryOnMain];
            }
            pthread_mutex_lock(&strong->_overlayLock);
            CGFloat x = strong->_snapX;
            CGFloat y = strong->_snapY;
            BOOL vis = strong->_snapVisible;
            BOOL pressed = strong->_snapPressed;
            BOOL doRipple = strong->_snapRipple;
            strong->_snapRipple = NO;
            pthread_mutex_unlock(&strong->_overlayLock);

            [strong updateOverlayPositionOnMainWithX:x y:y visible:vis pressed:pressed];
            if (doRipple) {
                [strong triggerClickRippleOnMain];
            }
        });
    }
}

- (void)updateOverlayPositionOnMainWithX:(CGFloat)cx y:(CGFloat)cy visible:(BOOL)visible pressed:(BOOL)pressed {
    [self ensureOverlayWindow];
    _cursorVisible = visible;
    if (!visible) {
        _overlayWindow.hidden = YES;
        _pillLabel.hidden = YES;
        _pillVisible = NO;
        return;
    }
    CGPoint wpt = [self windowPointFromLogicalPoint:CGPointMake(cx, cy)];
    _cursorView.center = wpt;
    _cursorView.layer.borderColor = pressed
        ? [[UIColor colorWithRed:0.12 green:0.72 blue:1.0 alpha:0.95] CGColor]
        : [[UIColor colorWithWhite:0.08 alpha:0.85] CGColor];
    _rippleView.center = wpt;
    if (_pillVisible && !_pillLabel.hidden) {
        UIView *container = _overlayWindow.rootViewController ? _overlayWindow.rootViewController.view : _overlayWindow;
        CGSize psz = _pillLabel.frame.size;
        CGFloat px = MIN(container.bounds.size.width - psz.width - 8.0, wpt.x + 14.0);
        CGFloat py = MIN(container.bounds.size.height - psz.height - 8.0, wpt.y + 16.0);
        _pillLabel.frame = CGRectMake(MAX(8.0, px), MAX(20.0, py), psz.width, psz.height);
    }
    _overlayWindow.hidden = NO;
    uint64_t nowNs = clock_gettime_nsec_np(CLOCK_UPTIME_RAW);
    if (!_autoHideTimer || nowNs - _lastAutoHideResetNs > 250ULL * 1000000ULL) {
        _lastAutoHideResetNs = nowNs;
        [self resetAutoHideTimerOnMain];
    }
}

- (void)updateOverlayPositionOnMainVisible:(BOOL)visible {
    [self refreshScreenGeometryOnMain];
    [self updateOverlayPositionOnMainWithX:_cursorX y:_cursorY visible:visible pressed:_leftButtonDown];
}

- (void)triggerClickRippleOnMain {
    if (!_rippleView) return;
    _rippleView.transform = CGAffineTransformMakeScale(0.5, 0.5);
    _rippleView.alpha = 0.9;
    [UIView animateWithDuration:0.22 animations:^{
        self->_rippleView.transform = CGAffineTransformMakeScale(1.25, 1.25);
        self->_rippleView.alpha = 0.0;
    }];
}

- (void)resetAutoHideTimerOnMain {
    if (_autoHideTimer) {
        dispatch_source_cancel(_autoHideTimer);
        _autoHideTimer = nil;
    }
    _autoHideTimer = dispatch_source_create(DISPATCH_SOURCE_TYPE_TIMER, 0, 0, dispatch_get_main_queue());
    dispatch_source_set_timer(_autoHideTimer, dispatch_time(DISPATCH_TIME_NOW, (int64_t)(3.0 * NSEC_PER_SEC)), DISPATCH_TIME_FOREVER, 200 * NSEC_PER_MSEC);
    __weak typeof(self) weakSelf = self;
    dispatch_source_set_event_handler(_autoHideTimer, ^{
        BTHIDController *strong = weakSelf;
        if (!strong || strong->_leftButtonDown) return;
        strong->_cursorVisible = NO;
        strong->_overlayWindow.hidden = YES;
    });
    dispatch_resume(_autoHideTimer);
}

#pragma mark - HID Dispatch

- (void)dispatchDigitizerAtLogicalPoint:(CGPoint)pt range:(BOOL)range touch:(BOOL)touch move:(BOOL)isMove {
    if (!_hidAvailable || !_hidClient || !_fnCreateFingerEvent || !_fnDispatchEvent) return;
    CGPoint phys = [self physicalNormalizedFromLogicalPoint:pt];
    uint64_t ts = mach_absolute_time();
    uint32_t mask = isMove ? kBTHIDDigitizerEventPosition : (kBTHIDDigitizerEventRange | kBTHIDDigitizerEventTouch);
    uint64_t senderId = atomic_load(&_digitizerSenderID);

    CFTypeRef finger = _fnCreateFingerEvent(
        kCFAllocatorDefault, ts, 1, 2, mask,
        (BTHIDFloat)phys.x, (BTHIDFloat)phys.y, 0.0,
        0.0, 0.0,
        range ? true : false, touch ? true : false, 0);
    if (!finger) return;
    if (_fnSetIntValue) {
        _fnSetIntValue(finger, kBTHIDFieldIsBuiltIn, 1);
        _fnSetIntValue(finger, kBTHIDFieldDigitizerIsDisplayIntegrated, 1);
    }
    if (_fnSetSenderID) {
        _fnSetSenderID(finger, senderId);
    }

    CFTypeRef eventToSend = finger;
    CFTypeRef parent = NULL;
    if (_fnCreateDigitizerEvent && _fnAppendEvent) {
        parent = _fnCreateDigitizerEvent(
            kCFAllocatorDefault, ts, 3 /* Hand */, 0, 0, mask, 0,
            (BTHIDFloat)phys.x, (BTHIDFloat)phys.y, 0.0,
            0.0, 0.0,
            range ? true : false, touch ? true : false, 0);
        if (parent) {
            if (_fnSetIntValue) {
                _fnSetIntValue(parent, kBTHIDFieldIsBuiltIn, 1);
                _fnSetIntValue(parent, kBTHIDFieldDigitizerIsDisplayIntegrated, 1);
            }
            if (_fnSetSenderID) {
                _fnSetSenderID(parent, senderId);
            }
            _fnAppendEvent(parent, finger);
            eventToSend = parent;
        }
    }

    _fnDispatchEvent(_hidClient, eventToSend);
    if (parent) CFRelease(parent);
    CFRelease(finger);
}

- (void)dispatchKeyboardUsagePage:(uint32_t)usagePage usage:(uint32_t)usage down:(BOOL)down {
    if (!_hidAvailable || !_hidClient || !_fnCreateKeyboardEvent || !_fnDispatchEvent) return;
    uint64_t ts = mach_absolute_time();
    CFTypeRef ev = _fnCreateKeyboardEvent(kCFAllocatorDefault, ts, usagePage, usage, down ? true : false, 0);
    if (!ev) return;
    if (_fnSetSenderID) {
        _fnSetSenderID(ev, 0x8000000817319372ULL);
    }
    _fnDispatchEvent(_hidClient, ev);
    CFRelease(ev);
}

- (void)dispatchHomeButton {
    [self dispatchKeyboardUsagePage:kBTHIDUsagePageConsumer usage:kBTHIDUsageConsumerMenu down:YES];
    dispatch_after(dispatch_time(DISPATCH_TIME_NOW, 45 * NSEC_PER_MSEC), _hidQueue, ^{
        [self dispatchKeyboardUsagePage:kBTHIDUsagePageConsumer usage:kBTHIDUsageConsumerMenu down:NO];
    });
}

- (void)dispatchBackSwipeFromLeftEdge {
    CGFloat y = MAX(60.0, MIN(_logicalSize.height - 60.0, _cursorY));
    const int steps = 6;
    [self dispatchDigitizerAtLogicalPoint:CGPointMake(4.0, y) range:YES touch:YES move:NO];
    for (int i = 1; i <= steps; i++) {
        CGFloat x = 4.0 + (MIN(220.0, _logicalSize.width * 0.45) * ((CGFloat)i / (CGFloat)steps));
        dispatch_after(dispatch_time(DISPATCH_TIME_NOW, (int64_t)(i * 16) * NSEC_PER_MSEC), _hidQueue, ^{
            [self dispatchDigitizerAtLogicalPoint:CGPointMake(x, y) range:YES touch:YES move:YES];
            if (i == steps) {
                [self dispatchDigitizerAtLogicalPoint:CGPointMake(x, y) range:NO touch:NO move:NO];
            }
        });
    }
}

- (void)dispatchLongPressAtPoint:(CGPoint)pt {
    [self dispatchDigitizerAtLogicalPoint:pt range:YES touch:YES move:NO];
    [self scheduleOverlayUpdateVisible:YES ripple:YES refreshGeometry:NO];
    dispatch_after(dispatch_time(DISPATCH_TIME_NOW, 550 * NSEC_PER_MSEC), _hidQueue, ^{
        [self dispatchDigitizerAtLogicalPoint:pt range:NO touch:NO move:NO];
        [self scheduleOverlayUpdateVisible:YES ripple:NO refreshGeometry:NO];
    });
}

- (void)dispatchWheelDx:(int32_t)dx dy:(int32_t)dy {
    CGFloat cx = MIN(MAX(20.0, _cursorX), MAX(20.0, _logicalSize.width - 20.0));
    CGFloat cy = MIN(MAX(40.0, _cursorY), MAX(40.0, _logicalSize.height - 40.0));
    CGFloat stepY = (CGFloat)MAX(-360, MIN(360, dy)) * 0.65;
    CGFloat stepX = (CGFloat)MAX(-360, MIN(360, dx)) * 0.65;
    if (fabs(stepY) < 6.0 && dy != 0) stepY = (dy > 0) ? 22.0 : -22.0;
    if (fabs(stepX) < 6.0 && dx != 0) stepX = (dx > 0) ? 22.0 : -22.0;

    const int steps = 8;
    [self dispatchDigitizerAtLogicalPoint:CGPointMake(cx, cy) range:YES touch:YES move:NO];
    for (int i = 1; i <= steps; i++) {
        CGFloat t = (CGFloat)i / (CGFloat)steps;
        CGFloat eased = 1.0 - (1.0 - t) * (1.0 - t); // ease-out quadratic for natural touch momentum
        CGPoint p = CGPointMake(
            MIN(MAX(8.0, cx + stepX * eased), MAX(8.0, _logicalSize.width - 8.0)),
            MIN(MAX(8.0, cy + stepY * eased), MAX(8.0, _logicalSize.height - 8.0)));
        dispatch_after(dispatch_time(DISPATCH_TIME_NOW, (int64_t)(i * 12) * NSEC_PER_MSEC), _hidQueue, ^{
            [self dispatchDigitizerAtLogicalPoint:p range:YES touch:YES move:YES];
            if (i == steps) {
                [self dispatchDigitizerAtLogicalPoint:p range:NO touch:NO move:NO];
            }
        });
    }
}

- (void)dispatchUnicodeString:(NSString *)text {
    if (text.length == 0) return;
    dispatch_async(dispatch_get_main_queue(), ^{
        UIPasteboard *pb = [UIPasteboard generalPasteboard];
        NSString *previous = [pb.string copy];
        pb.string = text;
        dispatch_async(self->_hidQueue, ^{
            [self dispatchKeyboardUsagePage:kBTHIDUsagePageKeyboard usage:kBTHIDUsageLeftGui down:YES];
            [self dispatchKeyboardUsagePage:kBTHIDUsagePageKeyboard usage:kBTHIDUsageKeyV down:YES];
            [self dispatchKeyboardUsagePage:kBTHIDUsagePageKeyboard usage:kBTHIDUsageKeyV down:NO];
            [self dispatchKeyboardUsagePage:kBTHIDUsagePageKeyboard usage:kBTHIDUsageLeftGui down:NO];
            dispatch_after(dispatch_time(DISPATCH_TIME_NOW, 150 * NSEC_PER_MSEC), dispatch_get_main_queue(), ^{
                if ([[UIPasteboard generalPasteboard].string isEqualToString:text]) {
                    [UIPasteboard generalPasteboard].string = previous ?: @"";
                }
            });
        });
    });
}

- (void)releaseAllLockedOnHidQueue {
    if (_leftButtonDown) {
        _leftButtonDown = NO;
        [self dispatchDigitizerAtLogicalPoint:CGPointMake(_cursorX, _cursorY) range:NO touch:NO move:NO];
    }
    if (_heldModifierHidMask != 0) {
        static const uint32_t modUsages[8] = { 0xE0, 0xE1, 0xE2, 0xE3, 0xE4, 0xE5, 0xE6, 0xE7 };
        for (int i = 0; i < 8; i++) {
            if (_heldModifierHidMask & (1u << i)) {
                [self dispatchKeyboardUsagePage:kBTHIDUsagePageKeyboard usage:modUsages[i] down:NO];
            }
        }
        _heldModifierHidMask = 0;
    }
    dispatch_async(dispatch_get_main_queue(), ^{
        [self updateOverlayPositionOnMainVisible:NO];
    });
}

#pragma mark - Watchdog & Socket Server

- (void)startWatchdogTimer {
    _watchdogTimer = dispatch_source_create(DISPATCH_SOURCE_TYPE_TIMER, 0, 0, _hidQueue);
    dispatch_source_set_timer(_watchdogTimer, dispatch_time(DISPATCH_TIME_NOW, 200 * NSEC_PER_MSEC), 200 * NSEC_PER_MSEC, 50 * NSEC_PER_MSEC);
    __weak typeof(self) weakSelf = self;
    dispatch_source_set_event_handler(_watchdogTimer, ^{
        BTHIDController *strong = weakSelf;
        if (!strong) return;
        if (!strong->_leftButtonDown && strong->_heldModifierHidMask == 0) return;
        uint64_t nowNs = clock_gettime_nsec_np(CLOCK_UPTIME_RAW);
        if (nowNs > strong->_lastPacketNs && (nowNs - strong->_lastPacketNs) > 500ULL * 1000000ULL) {
            [strong releaseAllLockedOnHidQueue];
        }
    });
    dispatch_resume(_watchdogTimer);
}

static bool writeExactFd(int fd, const void *buf, size_t len) {
    const uint8_t *p = (const uint8_t *)buf;
    size_t sent = 0;
    while (sent < len) {
        ssize_t n = write(fd, p + sent, len - sent);
        if (n <= 0) {
            if (n < 0 && errno == EINTR) continue;
            return false;
        }
        sent += (size_t)n;
    }
    return true;
}

static bool readExactFd(int fd, void *buf, size_t len) {
    uint8_t *p = (uint8_t *)buf;
    size_t got = 0;
    while (got < len) {
        ssize_t n = read(fd, p + got, len - got);
        if (n <= 0) {
            if (n < 0 && errno == EINTR) continue;
            return false;
        }
        got += (size_t)n;
    }
    return true;
}

- (void)sendPacketToClient:(const BTHidIpcPacket *)pkt payload:(const void *)payload {
    pthread_mutex_lock(&_clientLock);
    int fd = _clientFd;
    if (fd >= 0) {
        bool ok = writeExactFd(fd, pkt, sizeof(*pkt));
        if (ok && pkt->payloadLen > 0 && payload) {
            ok = writeExactFd(fd, payload, pkt->payloadLen);
        }
        (void)ok;
    }
    pthread_mutex_unlock(&_clientLock);
}

- (void)acceptConnectedClient:(int)client {
    pthread_mutex_lock(&_clientLock);
    int old = _clientFd;
    _clientFd = client;
    pthread_mutex_unlock(&_clientLock);
    if (old >= 0) {
        shutdown(old, SHUT_RDWR);
        close(old);
    }

    [self handleClientLoop:client];

    pthread_mutex_lock(&_clientLock);
    if (_clientFd == client) {
        _clientFd = -1;
    }
    pthread_mutex_unlock(&_clientLock);
    close(client);

    dispatch_async(_hidQueue, ^{
        [self releaseAllLockedOnHidQueue];
    });
}

- (void)runSocketServer {
    unlink(BT_HID_SOCKET_PATH);
    int fd = socket(AF_UNIX, SOCK_STREAM, 0);
    if (fd < 0) return;

    struct sockaddr_un addr;
    memset(&addr, 0, sizeof(addr));
    addr.sun_family = AF_UNIX;
    strncpy(addr.sun_path, BT_HID_SOCKET_PATH, sizeof(addr.sun_path) - 1);

    if (bind(fd, (struct sockaddr *)&addr, sizeof(addr)) != 0) {
        close(fd);
        return;
    }
    chmod(BT_HID_SOCKET_PATH, 0660);
    if (listen(fd, 4) != 0) {
        close(fd);
        return;
    }
    _listenFd = fd;

    uid_t myUid = geteuid();
    while (true) {
        int client = accept(fd, NULL, NULL);
        if (client < 0) {
            if (errno == EINTR) continue;
            break;
        }
        uid_t peerUid = (uid_t)-1;
        gid_t peerGid = (gid_t)-1;
        if (getpeereid(client, &peerUid, &peerGid) != 0 || (peerUid != myUid && peerUid != 0)) {
            close(client);
            continue;
        }
        int yes = 1;
        setsockopt(client, SOL_SOCKET, SO_NOSIGPIPE, &yes, sizeof(yes));
        [self acceptConnectedClient:client];
    }
}

- (void)runTcpServer {
    int fd = socket(AF_INET, SOCK_STREAM, 0);
    if (fd < 0) return;
    int yes = 1;
    setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &yes, sizeof(yes));

    struct sockaddr_in addr;
    memset(&addr, 0, sizeof(addr));
    addr.sin_len = sizeof(addr);
    addr.sin_family = AF_INET;
    addr.sin_port = htons((uint16_t)BT_HID_TCP_PORT);
    addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);

    if (bind(fd, (struct sockaddr *)&addr, sizeof(addr)) != 0 || listen(fd, 4) != 0) {
        close(fd);
        return;
    }
    _tcpListenFd = fd;

    while (true) {
        int client = accept(fd, NULL, NULL);
        if (client < 0) {
            if (errno == EINTR) continue;
            break;
        }
        int on = 1;
        setsockopt(client, SOL_SOCKET, SO_NOSIGPIPE, &on, sizeof(on));
        setsockopt(client, IPPROTO_TCP, TCP_NODELAY, &on, sizeof(on));
        [self acceptConnectedClient:client];
    }
}

- (void)handleClientLoop:(int)client {
    while (true) {
        BTHidIpcPacket pkt;
        if (!readExactFd(client, &pkt, sizeof(pkt))) break;
        if (pkt.magic != BT_HID_MAGIC || pkt.payloadLen > BT_HID_MAX_PAYLOAD) break;

        NSData *payloadData = nil;
        if (pkt.payloadLen > 0) {
            NSMutableData *buf = [NSMutableData dataWithLength:pkt.payloadLen];
            if (!readExactFd(client, buf.mutableBytes, pkt.payloadLen)) break;
            payloadData = buf;
        }

        if (pkt.type == BT_HID_MSG_PING) {
            dispatch_async(_hidQueue, ^{
                self->_lastPacketNs = clock_gettime_nsec_np(CLOCK_UPTIME_RAW);
            });
            BTHidIpcPacket pong;
            memset(&pong, 0, sizeof(pong));
            pong.magic = BT_HID_MAGIC;
            pong.type = BT_HID_MSG_PONG;
            pong.x = (int32_t)_logicalSize.width;
            pong.y = (int32_t)_logicalSize.height;
            pong.extra = _hidAvailable ? 1u : 0u;
            pong.flags = (uint16_t)_orientation;
            [self sendPacketToClient:&pong payload:NULL];
            continue;
        }

        dispatch_async(_hidQueue, ^{
            [self processPacket:pkt payload:payloadData];
        });
    }
}

- (void)processPacket:(BTHidIpcPacket)pkt payload:(NSData *)payload {
    _lastPacketNs = clock_gettime_nsec_np(CLOCK_UPTIME_RAW);

    switch ((BTHidMsgType)pkt.type) {
        case BT_HID_MSG_SET_EDGES:
            _activeEdgesMask = pkt.extra;
            _rightClickMode = pkt.flags;
            break;

        case BT_HID_MSG_EDGE_ENTER: {
            if (_activeEdgesMask == 0 && pkt.flags < 4) {
                _activeEdgesMask = (1u << pkt.flags);
            }
            CGFloat w = MAX(1.0, _logicalSize.width);
            CGFloat h = MAX(1.0, _logicalSize.height);
            CGFloat frac = MIN(1.0, MAX(0.0, (CGFloat)pkt.dx / 65535.0));
            const CGFloat entryInset = 28.0;
            switch (pkt.flags) {
                case 0: /* Left */
                    _cursorX = MIN(entryInset, w * 0.45);
                    _cursorY = MAX(entryInset, MIN(h - entryInset, frac * h));
                    break;
                case 1: /* Right */
                    _cursorX = MAX(w * 0.55, w - entryInset);
                    _cursorY = MAX(entryInset, MIN(h - entryInset, frac * h));
                    break;
                case 2: /* Top */
                    _cursorX = MAX(entryInset, MIN(w - entryInset, frac * w));
                    _cursorY = MIN(entryInset, h * 0.45);
                    break;
                case 3: /* Bottom */
                default:
                    _cursorX = MAX(entryInset, MIN(w - entryInset, frac * w));
                    _cursorY = MAX(h * 0.55, h - entryInset);
                    break;
            }
            _edgeEnterNs = _lastPacketNs;
            _edgeOverscroll = 0.0;
            _overscrollEdge = -1;
            [self scheduleOverlayUpdateVisible:YES ripple:YES refreshGeometry:YES];
            break;
        }

        case BT_HID_MSG_MOVE: {
            CGFloat w = MAX(1.0, _logicalSize.width);
            CGFloat h = MAX(1.0, _logicalSize.height);
            int32_t rawDx = MAX(-120, MIN(120, pkt.dx));
            int32_t rawDy = MAX(-120, MIN(120, pkt.dy));
            CGFloat nx = _cursorX + ((CGFloat)rawDx * 0.55);
            CGFloat ny = _cursorY + ((CGFloat)rawDy * 0.55);

            BOOL graceElapsed = (_edgeEnterNs == 0) || (_lastPacketNs >= _edgeEnterNs && (_lastPacketNs - _edgeEnterNs) >= 350ULL * 1000000ULL);
            int candidateEdge = -1;
            CGFloat over = 0.0;
            uint16_t crossNorm = 0;
            if (nx < 0.0 && (_activeEdgesMask & BT_HID_EDGE_LEFT)) {
                candidateEdge = 0;
                over = -nx;
                crossNorm = (uint16_t)(MIN(1.0, MAX(0.0, ny / h)) * 65535.0);
            } else if (nx >= w && (_activeEdgesMask & BT_HID_EDGE_RIGHT)) {
                candidateEdge = 1;
                over = (nx - (w - 1.0));
                crossNorm = (uint16_t)(MIN(1.0, MAX(0.0, ny / h)) * 65535.0);
            } else if (ny < 0.0 && (_activeEdgesMask & BT_HID_EDGE_TOP)) {
                candidateEdge = 2;
                over = -ny;
                crossNorm = (uint16_t)(MIN(1.0, MAX(0.0, nx / w)) * 65535.0);
            } else if (ny >= h && (_activeEdgesMask & BT_HID_EDGE_BOTTOM)) {
                candidateEdge = 3;
                over = (ny - (h - 1.0));
                crossNorm = (uint16_t)(MIN(1.0, MAX(0.0, nx / w)) * 65535.0);
            }

            if (candidateEdge >= 0) {
                if (graceElapsed) {
                    if (_overscrollEdge != candidateEdge) {
                        _overscrollEdge = candidateEdge;
                        _edgeOverscroll = 0.0;
                    }
                    _edgeOverscroll += over;
                    if (_edgeOverscroll >= 18.0) {
                        _edgeOverscroll = 0.0;
                        _overscrollEdge = -1;
                        [self releaseAllLockedOnHidQueue];
                        BTHidIpcPacket out;
                        memset(&out, 0, sizeof(out));
                        out.magic = BT_HID_MAGIC;
                        out.type = BT_HID_MSG_EDGE_CROSS;
                        out.flags = (uint16_t)candidateEdge;
                        out.dx = (int32_t)crossNorm;
                        [self sendPacketToClient:&out payload:NULL];
                        break;
                    }
                }
            } else {
                _overscrollEdge = -1;
                _edgeOverscroll = 0.0;
            }

            _cursorX = MIN(MAX(2.0, nx), MAX(2.0, w - 2.0));
            _cursorY = MIN(MAX(2.0, ny), MAX(2.0, h - 2.0));
            if (_leftButtonDown) {
                [self dispatchDigitizerAtLogicalPoint:CGPointMake(_cursorX, _cursorY) range:YES touch:YES move:YES];
            }
            [self scheduleOverlayUpdateVisible:YES ripple:NO refreshGeometry:NO];
            break;
        }

        case BT_HID_MSG_MOUSE_DOWN: {
            uint32_t button = pkt.code;
            if (button == 1 || button == 0) {
                _leftButtonDown = YES;
                [self dispatchDigitizerAtLogicalPoint:CGPointMake(_cursorX, _cursorY) range:YES touch:YES move:NO];
                [self scheduleOverlayUpdateVisible:YES ripple:YES refreshGeometry:NO];
            } else if (button == 2) {
                if (_rightClickMode == 1) {
                    [self dispatchHomeButton];
                } else if (_rightClickMode == 2) {
                    [self dispatchLongPressAtPoint:CGPointMake(_cursorX, _cursorY)];
                } else {
                    [self dispatchBackSwipeFromLeftEdge];
                }
            } else if (button == 3) {
                [self dispatchHomeButton];
            }
            break;
        }

        case BT_HID_MSG_MOUSE_UP: {
            uint32_t button = pkt.code;
            if ((button == 1 || button == 0) && _leftButtonDown) {
                _leftButtonDown = NO;
                [self dispatchDigitizerAtLogicalPoint:CGPointMake(_cursorX, _cursorY) range:NO touch:NO move:NO];
                [self scheduleOverlayUpdateVisible:YES ripple:NO refreshGeometry:NO];
            }
            break;
        }

        case BT_HID_MSG_WHEEL:
            [self dispatchWheelDx:pkt.dx dy:pkt.dy];
            break;

        case BT_HID_MSG_KEY_DOWN: {
            if (pkt.code == 0x29u /* Escape */) {
                [self dispatchHomeButton];
                break;
            }
            if (pkt.code >= 0xE0u && pkt.code <= 0xE7u) {
                _heldModifierHidMask |= (1u << (pkt.code - 0xE0u));
            }
            [self dispatchKeyboardUsagePage:kBTHIDUsagePageKeyboard usage:pkt.code down:YES];
            break;
        }

        case BT_HID_MSG_KEY_UP: {
            if (pkt.code == 0x29u) break;
            if (pkt.code >= 0xE0u && pkt.code <= 0xE7u) {
                _heldModifierHidMask &= ~(1u << (pkt.code - 0xE0u));
            }
            [self dispatchKeyboardUsagePage:kBTHIDUsagePageKeyboard usage:pkt.code down:NO];
            break;
        }

        case BT_HID_MSG_UNICODE: {
            if (payload.length > 0) {
                NSString *text = [[NSString alloc] initWithData:payload encoding:NSUTF8StringEncoding];
                if (text.length > 0) {
                    [self dispatchUnicodeString:text];
                }
            }
            break;
        }

        case BT_HID_MSG_DRAG_PILL: {
            NSString *label = (payload.length > 0) ? [[NSString alloc] initWithData:payload encoding:NSUTF8StringEncoding] : nil;
            BOOL show = (pkt.flags != 0) && label.length > 0;
            dispatch_async(dispatch_get_main_queue(), ^{
                [self ensureOverlayWindow];
                self->_pillVisible = show;
                if (show) {
                    self->_pillLabel.text = [NSString stringWithFormat:@"  %@  ", label];
                    [self->_pillLabel sizeToFit];
                    CGRect f = self->_pillLabel.frame;
                    self->_pillLabel.frame = CGRectMake(f.origin.x, f.origin.y, MIN(220.0, f.size.width + 12.0), MAX(22.0, f.size.height + 6.0));
                    self->_pillLabel.hidden = NO;
                    [self updateOverlayPositionOnMainVisible:YES];
                } else {
                    self->_pillLabel.hidden = YES;
                }
            });
            break;
        }

        case BT_HID_MSG_RELEASE:
            [self releaseAllLockedOnHidQueue];
            break;

        default:
            break;
    }
}

@end

__attribute__((constructor))
static void backthread_hid_init(void) {
    NSString *bundleId = NSBundle.mainBundle.bundleIdentifier;
    if (![bundleId isEqualToString:@"com.apple.springboard"]) {
        return;
    }
    [[BTHIDController shared] start];
}
