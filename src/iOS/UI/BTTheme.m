#import "BTTheme.h"

/* Fallback for cross-compilation toolchains lacking Apple compiler-rt builtins (e.g. Linux clang + Theos). */
__attribute__((weak))
int32_t __isOSVersionAtLeast(int32_t major, int32_t minor, int32_t subminor) {
    NSOperatingSystemVersion ver = { major, minor, subminor };
    return [[NSProcessInfo processInfo] isOperatingSystemAtLeastVersion:ver] ? 1 : 0;
}

@implementation BTTheme

+ (UIColor *)canvasColor {
    if (@available(iOS 13.0, *)) {
        return [UIColor systemBackgroundColor];
    }
    return [UIColor colorWithRed:0.0 green:0.0 blue:0.0 alpha:1.0];
}

+ (UIColor *)groupedBackgroundColor {
    if (@available(iOS 13.0, *)) {
        return [UIColor systemGroupedBackgroundColor];
    }
    return [UIColor colorWithRed:0.0 green:0.0 blue:0.0 alpha:1.0];
}

+ (UIColor *)surfaceColor {
    if (@available(iOS 13.0, *)) {
        return [UIColor secondarySystemGroupedBackgroundColor];
    }
    return [UIColor colorWithRed:0.110 green:0.110 blue:0.118 alpha:1.0];
}

+ (UIColor *)elevatedColor {
    if (@available(iOS 13.0, *)) {
        return [UIColor tertiarySystemBackgroundColor];
    }
    return [UIColor colorWithRed:0.173 green:0.173 blue:0.180 alpha:1.0];
}

+ (UIColor *)pillColor {
    if (@available(iOS 13.0, *)) {
        return [UIColor secondarySystemFillColor];
    }
    return [UIColor colorWithRed:0.173 green:0.173 blue:0.180 alpha:1.0];
}

+ (UIColor *)hairlineColor {
    if (@available(iOS 13.0, *)) {
        return [UIColor separatorColor];
    }
    return [UIColor colorWithRed:0.220 green:0.220 blue:0.227 alpha:1.0];
}

+ (UIColor *)systemTintColor {
    if (@available(iOS 13.0, *)) {
        return [UIColor systemBlueColor];
    }
    return [UIColor colorWithRed:0.039 green:0.518 blue:1.000 alpha:1.0];
}

+ (UIColor *)accentTeal {
    if (@available(iOS 13.0, *)) {
        return [UIColor systemBlueColor];
    }
    return [UIColor colorWithRed:0.039 green:0.518 blue:1.000 alpha:1.0];
}

+ (UIColor *)accentBlue {
    return [self systemTintColor];
}

+ (UIColor *)accentAmber {
    if (@available(iOS 13.0, *)) {
        return [UIColor systemOrangeColor];
    }
    return [UIColor colorWithRed:1.000 green:0.624 blue:0.039 alpha:1.0];
}

+ (UIColor *)accentGreen {
    if (@available(iOS 13.0, *)) {
        return [UIColor systemGreenColor];
    }
    return [UIColor colorWithRed:0.188 green:0.820 blue:0.345 alpha:1.0];
}

+ (UIColor *)accentRed {
    if (@available(iOS 13.0, *)) {
        return [UIColor systemRedColor];
    }
    return [UIColor colorWithRed:1.000 green:0.271 blue:0.227 alpha:1.0];
}

+ (UIColor *)textPrimary {
    if (@available(iOS 13.0, *)) {
        return [UIColor labelColor];
    }
    return [UIColor colorWithWhite:0.98 alpha:1.0];
}

+ (UIColor *)textSecondary {
    if (@available(iOS 13.0, *)) {
        return [UIColor secondaryLabelColor];
    }
    return [UIColor colorWithWhite:0.65 alpha:1.0];
}

+ (UIColor *)textMuted {
    if (@available(iOS 13.0, *)) {
        return [UIColor tertiaryLabelColor];
    }
    return [UIColor colorWithWhite:0.46 alpha:1.0];
}

+ (UIFont *)dynamicFontForTextStyle:(UIFontTextStyle)style
                             weight:(UIFontWeight)weight
                       maxPointSize:(CGFloat)maxPointSize {
    UIFontDescriptor *desc = [UIFontDescriptor preferredFontDescriptorWithTextStyle:style];
    CGFloat baseSize = desc.pointSize > 0 ? desc.pointSize : 15.0;
    UIFont *base = [UIFont systemFontOfSize:baseSize weight:weight];
    UIFontMetrics *metrics = [UIFontMetrics metricsForTextStyle:style];
    return maxPointSize > 0
        ? [metrics scaledFontForFont:base maximumPointSize:maxPointSize]
        : [metrics scaledFontForFont:base];
}

+ (UILabel *)labelWithSize:(CGFloat)size weight:(UIFontWeight)weight color:(UIColor *)color {
    UILabel *label = [UILabel new];
    label.font = [UIFont systemFontOfSize:size weight:weight];
    label.textColor = color ?: [self textPrimary];
    label.numberOfLines = 1;
    return label;
}

+ (UIButton *)pillButtonWithTitle:(NSString *)title target:(id)target action:(SEL)action {
    UIButton *button = [UIButton buttonWithType:UIButtonTypeSystem];
    [button setTitle:title forState:UIControlStateNormal];
    button.titleLabel.font = [UIFont systemFontOfSize:14 weight:UIFontWeightSemibold];
    [button setTitleColor:[self textPrimary] forState:UIControlStateNormal];
    [button setTitleColor:[self textMuted] forState:UIControlStateDisabled];
    button.backgroundColor = [self pillColor];
    button.layer.cornerRadius = 10;
#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Wdeprecated-declarations"
    button.contentEdgeInsets = UIEdgeInsetsMake(8, 14, 8, 14);
#pragma clang diagnostic pop
    [button.heightAnchor constraintGreaterThanOrEqualToConstant:44].active = YES;
    if (target && action) {
        [button addTarget:target action:action forControlEvents:UIControlEventTouchUpInside];
    }
    return button;
}

+ (UIButton *)compactPillButtonWithTitle:(NSString *)title target:(id)target action:(SEL)action {
    UIButton *button = [UIButton buttonWithType:UIButtonTypeSystem];
    [button setTitle:title forState:UIControlStateNormal];
    button.titleLabel.font = [UIFont systemFontOfSize:12.5 weight:UIFontWeightSemibold];
    [button setTitleColor:[self textPrimary] forState:UIControlStateNormal];
    [button setTitleColor:[self textMuted] forState:UIControlStateDisabled];
    button.backgroundColor = [self pillColor];
    button.layer.cornerRadius = 8;
#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Wdeprecated-declarations"
    button.contentEdgeInsets = UIEdgeInsetsMake(5, 10, 5, 10);
#pragma clang diagnostic pop
    [button.heightAnchor constraintGreaterThanOrEqualToConstant:32].active = YES;
    if (target && action) {
        [button addTarget:target action:action forControlEvents:UIControlEventTouchUpInside];
    }
    return button;
}

+ (UIButton *)primaryButtonWithTitle:(NSString *)title target:(id)target action:(SEL)action {
    UIButton *button = [UIButton buttonWithType:UIButtonTypeSystem];
    [button setTitle:title forState:UIControlStateNormal];
    button.titleLabel.font = [UIFont systemFontOfSize:15 weight:UIFontWeightSemibold];
    [button setTitleColor:[UIColor whiteColor] forState:UIControlStateNormal];
    [button setTitleColor:[UIColor colorWithWhite:1.0 alpha:0.45] forState:UIControlStateDisabled];
    button.backgroundColor = [self systemTintColor];
    button.layer.cornerRadius = 10;
#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Wdeprecated-declarations"
    button.contentEdgeInsets = UIEdgeInsetsMake(8, 16, 8, 16);
#pragma clang diagnostic pop
    [button.heightAnchor constraintGreaterThanOrEqualToConstant:44].active = YES;
    if (target && action) {
        [button addTarget:target action:action forControlEvents:UIControlEventTouchUpInside];
    }
    return button;
}

+ (UIView *)cardView {
    UIView *view = [UIView new];
    view.backgroundColor = [self surfaceColor];
    view.layer.cornerRadius = 10;
    return view;
}

+ (UIView *)nativeBlurBackgroundWithCornerRadius:(CGFloat)cornerRadius darker:(BOOL)darker {
    if (UIAccessibilityIsReduceTransparencyEnabled()) {
        UIView *fallback = [UIView new];
        fallback.backgroundColor = [UIColor colorWithRed:0.08 green:0.09 blue:0.11 alpha:(darker ? 0.86 : 0.74)];
        fallback.layer.cornerRadius = cornerRadius;
        fallback.layer.borderWidth = 0.5;
        fallback.layer.borderColor = [UIColor colorWithWhite:1.0 alpha:0.12].CGColor;
        fallback.clipsToBounds = YES;
        fallback.userInteractionEnabled = NO;
        return fallback;
    }

    UIBlurEffectStyle style;
    if (@available(iOS 13.0, *)) {
        style = darker ? UIBlurEffectStyleSystemChromeMaterialDark : UIBlurEffectStyleSystemThinMaterialDark;
    } else {
        style = UIBlurEffectStyleDark;
    }
    UIVisualEffectView *blur = [[UIVisualEffectView alloc] initWithEffect:[UIBlurEffect effectWithStyle:style]];
    blur.contentView.backgroundColor = [UIColor colorWithRed:0.05 green:0.06 blue:0.09 alpha:(darker ? 0.28 : 0.14)];
    blur.layer.cornerRadius = cornerRadius;
    blur.layer.borderWidth = 0.5;
    blur.layer.borderColor = [UIColor colorWithWhite:1.0 alpha:0.12].CGColor;
    blur.clipsToBounds = YES;
    blur.userInteractionEnabled = NO;
    return blur;
}

+ (void)styleChipLabel:(UILabel *)label accent:(UIColor *)accent {
    label.font = [UIFont systemFontOfSize:11 weight:UIFontWeightSemibold];
    label.textColor = accent;
    label.backgroundColor = [accent colorWithAlphaComponent:0.14];
    label.layer.cornerRadius = 6;
    label.clipsToBounds = YES;
    label.textAlignment = NSTextAlignmentCenter;
}

+ (NSString *)formatDuration:(double)seconds {
    if (!isfinite(seconds) || seconds < 0) return @"0:00";
    long total = (long)llround(seconds);
    long hours = total / 3600;
    long mins = (total % 3600) / 60;
    long secs = total % 60;
    if (hours > 0) {
        return [NSString stringWithFormat:@"%ld:%02ld:%02ld", hours, mins, secs];
    }
    return [NSString stringWithFormat:@"%ld:%02ld", mins, secs];
}

+ (NSString *)displayModeName:(NSString *)mode {
    if ([mode isEqualToString:@"DirectInternet"]) return @"Direct Wi-Fi";
    if ([mode isEqualToString:@"BufferedUsb"]) return @"Buffered USB";
    if ([mode isEqualToString:@"LivePcm"]) return @"Live USB Audio";
    if ([mode isEqualToString:@"RemoteControl"]) return @"Remote Control";
    return mode.length ? mode : @"Live Audio";
}

+ (NSString *)displayOwnerName:(NSString *)owner stage:(NSString *)stage {
    if ([owner isEqualToString:@"iPhoneOwned"] || [stage isEqualToString:@"confirmed"]) return @"Playing on iPhone";
    if ([owner isEqualToString:@"TransferPending"] || [stage isEqualToString:@"connecting"] || [stage isEqualToString:@"buffering"]) return @"Handing off…";
    if ([owner isEqualToString:@"TransferFailed"] || [stage isEqualToString:@"failed"]) return @"Handoff failed";
    if ([owner isEqualToString:@"ReturningToWindows"]) return @"Returning to PC";
    return @"PC Audio";
}

+ (UIImage *)glyphNamed:(NSString *)name size:(CGFloat)size {
    CGSize canvas = CGSizeMake(size, size);
    UIGraphicsImageRendererFormat *fmt = [UIGraphicsImageRendererFormat defaultFormat];
    fmt.opaque = NO;
    UIGraphicsImageRenderer *renderer = [[UIGraphicsImageRenderer alloc] initWithSize:canvas format:fmt];
    UIImage *img = [renderer imageWithActions:^(UIGraphicsImageRendererContext *ctx) {
        CGContextRef c = ctx.CGContext;
        [[UIColor whiteColor] setFill];
        [[UIColor whiteColor] setStroke];
        CGFloat s = size;
        CGFloat lw = MAX(1.8, s * 0.095);
        CGContextSetLineWidth(c, lw);
        CGContextSetLineCap(c, kCGLineCapRound);
        CGContextSetLineJoin(c, kCGLineJoinRound);

        if ([name isEqualToString:@"menu"]) {
            CGFloat x1 = s * 0.16, x2 = s * 0.84;
            CGFloat ys[3] = { s * 0.27, s * 0.50, s * 0.73 };
            for (int i = 0; i < 3; i++) {
                CGContextMoveToPoint(c, x1, ys[i]);
                CGContextAddLineToPoint(c, x2, ys[i]);
            }
            CGContextStrokePath(c);
        } else if ([name isEqualToString:@"play"]) {
            UIBezierPath *p = [UIBezierPath bezierPath];
            [p moveToPoint:CGPointMake(s * 0.30, s * 0.18)];
            [p addLineToPoint:CGPointMake(s * 0.82, s * 0.50)];
            [p addLineToPoint:CGPointMake(s * 0.30, s * 0.82)];
            [p closePath];
            [p fill];
        } else if ([name isEqualToString:@"pause"]) {
            CGFloat w = s * 0.18, h = s * 0.62, y = s * 0.19;
            [[UIBezierPath bezierPathWithRoundedRect:CGRectMake(s * 0.24, y, w, h) cornerRadius:w * 0.35] fill];
            [[UIBezierPath bezierPathWithRoundedRect:CGRectMake(s * 0.58, y, w, h) cornerRadius:w * 0.35] fill];
        } else if ([name isEqualToString:@"previous"]) {
            CGFloat bw = s * 0.11, h = s * 0.54, y = s * 0.23;
            [[UIBezierPath bezierPathWithRoundedRect:CGRectMake(s * 0.18, y, bw, h) cornerRadius:bw * 0.4] fill];
            UIBezierPath *p = [UIBezierPath bezierPath];
            [p moveToPoint:CGPointMake(s * 0.80, s * 0.22)];
            [p addLineToPoint:CGPointMake(s * 0.36, s * 0.50)];
            [p addLineToPoint:CGPointMake(s * 0.80, s * 0.78)];
            [p closePath];
            [p fill];
        } else if ([name isEqualToString:@"next"]) {
            CGFloat bw = s * 0.11, h = s * 0.54, y = s * 0.23;
            [[UIBezierPath bezierPathWithRoundedRect:CGRectMake(s * 0.71, y, bw, h) cornerRadius:bw * 0.4] fill];
            UIBezierPath *p = [UIBezierPath bezierPath];
            [p moveToPoint:CGPointMake(s * 0.20, s * 0.22)];
            [p addLineToPoint:CGPointMake(s * 0.64, s * 0.50)];
            [p addLineToPoint:CGPointMake(s * 0.20, s * 0.78)];
            [p closePath];
            [p fill];
        } else if ([name isEqualToString:@"close"]) {
            CGContextMoveToPoint(c, s * 0.24, s * 0.24);
            CGContextAddLineToPoint(c, s * 0.76, s * 0.76);
            CGContextMoveToPoint(c, s * 0.76, s * 0.24);
            CGContextAddLineToPoint(c, s * 0.24, s * 0.76);
            CGContextStrokePath(c);
        } else if ([name isEqualToString:@"music"]) {
            CGContextMoveToPoint(c, s * 0.36, s * 0.68);
            CGContextAddLineToPoint(c, s * 0.36, s * 0.26);
            CGContextAddLineToPoint(c, s * 0.76, s * 0.20);
            CGContextAddLineToPoint(c, s * 0.76, s * 0.60);
            CGContextStrokePath(c);
            CGContextFillEllipseInRect(c, CGRectMake(s * 0.20, s * 0.60, s * 0.20, s * 0.17));
            CGContextFillEllipseInRect(c, CGRectMake(s * 0.60, s * 0.52, s * 0.20, s * 0.17));
        } else if ([name isEqualToString:@"hub"]) {
            CGFloat g = s * 0.18, b = s * 0.26;
            [[UIBezierPath bezierPathWithRoundedRect:CGRectMake(g, g, b, b) cornerRadius:3] stroke];
            [[UIBezierPath bezierPathWithRoundedRect:CGRectMake(s - g - b, g, b, b) cornerRadius:3] stroke];
            [[UIBezierPath bezierPathWithRoundedRect:CGRectMake(g, s - g - b, b, b) cornerRadius:3] stroke];
            [[UIBezierPath bezierPathWithRoundedRect:CGRectMake(s - g - b, s - g - b, b, b) cornerRadius:3] stroke];
        } else if ([name isEqualToString:@"pip"]) {
            [[UIBezierPath bezierPathWithRoundedRect:CGRectMake(s * 0.14, s * 0.22, s * 0.72, s * 0.56) cornerRadius:4] stroke];
            [[UIBezierPath bezierPathWithRoundedRect:CGRectMake(s * 0.48, s * 0.46, s * 0.30, s * 0.24) cornerRadius:2.5] fill];
        } else if ([name isEqualToString:@"actions"]) {
            UIBezierPath *p = [UIBezierPath bezierPath];
            [p moveToPoint:CGPointMake(s * 0.56, s * 0.14)];
            [p addLineToPoint:CGPointMake(s * 0.24, s * 0.54)];
            [p addLineToPoint:CGPointMake(s * 0.50, s * 0.54)];
            [p addLineToPoint:CGPointMake(s * 0.42, s * 0.86)];
            [p addLineToPoint:CGPointMake(s * 0.76, s * 0.44)];
            [p addLineToPoint:CGPointMake(s * 0.50, s * 0.44)];
            [p closePath];
            [p fill];
        } else if ([name isEqualToString:@"worker"]) {
            [[UIBezierPath bezierPathWithRoundedRect:CGRectMake(s * 0.26, s * 0.26, s * 0.48, s * 0.48) cornerRadius:4] stroke];
            CGFloat m = s * 0.50;
            CGContextMoveToPoint(c, m, s * 0.12); CGContextAddLineToPoint(c, m, s * 0.24);
            CGContextMoveToPoint(c, m, s * 0.76); CGContextAddLineToPoint(c, m, s * 0.88);
            CGContextMoveToPoint(c, s * 0.12, m); CGContextAddLineToPoint(c, s * 0.24, m);
            CGContextMoveToPoint(c, s * 0.76, m); CGContextAddLineToPoint(c, s * 0.88, m);
            CGContextStrokePath(c);
        } else if ([name isEqualToString:@"bell"]) {
            UIBezierPath *p = [UIBezierPath bezierPath];
            [p moveToPoint:CGPointMake(s * 0.24, s * 0.68)];
            [p addLineToPoint:CGPointMake(s * 0.76, s * 0.68)];
            [p addCurveToPoint:CGPointMake(s * 0.50, s * 0.18) controlPoint1:CGPointMake(s * 0.70, s * 0.44) controlPoint2:CGPointMake(s * 0.68, s * 0.18)];
            [p addCurveToPoint:CGPointMake(s * 0.24, s * 0.68) controlPoint1:CGPointMake(s * 0.32, s * 0.18) controlPoint2:CGPointMake(s * 0.30, s * 0.44)];
            [p stroke];
            CGContextFillEllipseInRect(c, CGRectMake(s * 0.43, s * 0.74, s * 0.14, s * 0.10));
        } else {
            CGContextAddEllipseInRect(c, CGRectMake(s * 0.24, s * 0.24, s * 0.52, s * 0.52));
            CGContextStrokePath(c);
            CGContextFillEllipseInRect(c, CGRectMake(s * 0.41, s * 0.41, s * 0.18, s * 0.18));
        }
    }];
    return [img imageWithRenderingMode:UIImageRenderingModeAlwaysTemplate];
}

+ (UIImage *)symbolNamed:(NSString *)name size:(CGFloat)size {
    if (@available(iOS 13.0, *)) {
        NSString *sfName = @"circle.grid.2x2.fill";
        if ([name isEqualToString:@"media"] || [name isEqualToString:@"music"]) sfName = @"play.circle.fill";
        else if ([name isEqualToString:@"actions"]) sfName = @"square.grid.2x2.fill";
        else if ([name isEqualToString:@"activity"] || [name isEqualToString:@"bell"]) sfName = @"bell.fill";
        else if ([name isEqualToString:@"settings"]) sfName = @"gear";
        else if ([name isEqualToString:@"qr"]) sfName = @"qrcode.viewfinder";
        else if ([name isEqualToString:@"play"]) sfName = @"play.fill";
        else if ([name isEqualToString:@"pause"]) sfName = @"pause.fill";
        else if ([name isEqualToString:@"previous"]) sfName = @"backward.fill";
        else if ([name isEqualToString:@"next"]) sfName = @"forward.fill";
        else if ([name isEqualToString:@"close"]) sfName = @"xmark";
        UIImageSymbolConfiguration *cfg = [UIImageSymbolConfiguration configurationWithPointSize:size weight:UIImageSymbolWeightMedium];
        UIImage *sf = [UIImage systemImageNamed:sfName withConfiguration:cfg];
        if (sf) return sf;
    }
    NSString *fallback = name;
    if ([name isEqualToString:@"media"]) fallback = @"music";
    else if ([name isEqualToString:@"activity"]) fallback = @"bell";
    else if ([name isEqualToString:@"settings"]) fallback = @"worker";
    return [self glyphNamed:fallback size:size];
}

+ (void)applyDarkBarAppearanceToNavigationBar:(UINavigationBar *)bar {
    if (!bar) return;
    bar.tintColor = [self systemTintColor];
    if (@available(iOS 13.0, *)) {
        UINavigationBarAppearance *app = [UINavigationBarAppearance new];
        [app configureWithDefaultBackground];
        app.backgroundColor = [[self surfaceColor] colorWithAlphaComponent:0.92];
        app.titleTextAttributes = @{NSForegroundColorAttributeName: [self textPrimary]};
        app.largeTitleTextAttributes = @{NSForegroundColorAttributeName: [self textPrimary]};
        bar.standardAppearance = app;
        bar.scrollEdgeAppearance = app;
        if (@available(iOS 15.0, *)) {
            bar.compactAppearance = app;
        }
    } else {
        bar.barStyle = UIBarStyleBlack;
        bar.translucent = YES;
        bar.titleTextAttributes = @{NSForegroundColorAttributeName: [self textPrimary]};
    }
}

+ (void)applyDarkBarAppearanceToTabBar:(UITabBar *)bar {
    if (!bar) return;
    bar.tintColor = [self systemTintColor];
    if (@available(iOS 13.0, *)) {
        UITabBarAppearance *app = [UITabBarAppearance new];
        [app configureWithDefaultBackground];
        app.backgroundColor = [[self surfaceColor] colorWithAlphaComponent:0.94];
        bar.standardAppearance = app;
#if defined(__IPHONE_15_0) && __IPHONE_OS_VERSION_MAX_ALLOWED >= __IPHONE_15_0
        if (@available(iOS 15.0, *)) {
            bar.scrollEdgeAppearance = app;
        }
#endif
    } else {
        bar.barStyle = UIBarStyleBlack;
        bar.translucent = YES;
        bar.unselectedItemTintColor = [self textSecondary];
    }
}

@end
