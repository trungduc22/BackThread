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
    return [UIColor colorWithRed:1.0 green:1.0 blue:1.0 alpha:1.0];
}

+ (UIColor *)groupedBackgroundColor {
    if (@available(iOS 13.0, *)) {
        return [UIColor systemGroupedBackgroundColor];
    }
    return [UIColor colorWithRed:0.937 green:0.937 blue:0.957 alpha:1.0];
}

+ (UIColor *)surfaceColor {
    if (@available(iOS 13.0, *)) {
        return [UIColor secondarySystemGroupedBackgroundColor];
    }
    return [UIColor colorWithRed:1.0 green:1.0 blue:1.0 alpha:1.0];
}

+ (UIColor *)elevatedColor {
    if (@available(iOS 13.0, *)) {
        return [UIColor tertiarySystemBackgroundColor];
    }
    return [UIColor colorWithRed:0.949 green:0.949 blue:0.969 alpha:1.0];
}

+ (UIColor *)pillColor {
    if (@available(iOS 13.0, *)) {
        return [UIColor secondarySystemFillColor];
    }
    return [UIColor colorWithRed:0.463 green:0.463 blue:0.502 alpha:0.12];
}

+ (UIColor *)hairlineColor {
    if (@available(iOS 13.0, *)) {
        return [UIColor separatorColor];
    }
    return [UIColor colorWithRed:0.235 green:0.235 blue:0.263 alpha:0.22];
}

+ (UIColor *)systemTintColor {
    if (@available(iOS 13.0, *)) {
        return [UIColor systemBlueColor];
    }
    return [UIColor colorWithRed:0.000 green:0.478 blue:1.000 alpha:1.0];
}

+ (UIColor *)accentTeal {
    if (@available(iOS 13.0, *)) {
        return [UIColor systemBlueColor];
    }
    return [UIColor colorWithRed:0.000 green:0.478 blue:1.000 alpha:1.0];
}

+ (UIColor *)accentBlue {
    return [self systemTintColor];
}

+ (UIColor *)accentAmber {
    if (@available(iOS 13.0, *)) {
        return [UIColor systemOrangeColor];
    }
    return [UIColor colorWithRed:1.000 green:0.584 blue:0.000 alpha:1.0];
}

+ (UIColor *)accentGreen {
    if (@available(iOS 13.0, *)) {
        return [UIColor systemGreenColor];
    }
    return [UIColor colorWithRed:0.204 green:0.780 blue:0.349 alpha:1.0];
}

+ (UIColor *)accentRed {
    if (@available(iOS 13.0, *)) {
        return [UIColor systemRedColor];
    }
    return [UIColor colorWithRed:1.000 green:0.231 blue:0.188 alpha:1.0];
}

+ (UIColor *)textPrimary {
    if (@available(iOS 13.0, *)) {
        return [UIColor labelColor];
    }
    return [UIColor colorWithRed:0.0 green:0.0 blue:0.0 alpha:1.0];
}

+ (UIColor *)textSecondary {
    if (@available(iOS 13.0, *)) {
        return [UIColor secondaryLabelColor];
    }
    return [UIColor colorWithRed:0.424 green:0.424 blue:0.439 alpha:1.0];
}

+ (UIColor *)textMuted {
    if (@available(iOS 13.0, *)) {
        return [UIColor tertiaryLabelColor];
    }
    return [UIColor colorWithRed:0.557 green:0.557 blue:0.576 alpha:1.0];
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
        fallback.backgroundColor = darker ? [self elevatedColor] : [self surfaceColor];
        fallback.layer.cornerRadius = cornerRadius;
        fallback.layer.borderWidth = 0.5;
        fallback.layer.borderColor = [self hairlineColor].CGColor;
        fallback.clipsToBounds = YES;
        fallback.userInteractionEnabled = NO;
        return fallback;
    }

    UIBlurEffectStyle style;
    if (@available(iOS 13.0, *)) {
        style = darker ? UIBlurEffectStyleSystemChromeMaterial : UIBlurEffectStyleSystemThinMaterial;
    } else {
        style = darker ? UIBlurEffectStyleDark : UIBlurEffectStyleExtraLight;
    }
    UIVisualEffectView *blur = [[UIVisualEffectView alloc] initWithEffect:[UIBlurEffect effectWithStyle:style]];
    blur.layer.cornerRadius = cornerRadius;
    blur.layer.borderWidth = 0.5;
    blur.layer.borderColor = [self hairlineColor].CGColor;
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
    if ([mode isEqualToString:@"DirectInternet"]) return @"Đang phát trực tiếp trên iPhone";
    if ([mode isEqualToString:@"BufferedUsb"]) return @"Đang phát qua USB";
    if ([mode isEqualToString:@"LivePcm"]) return @"Âm thanh trực tiếp";
    if ([mode isEqualToString:@"RemoteControl"]) return @"Điều khiển từ xa";
    return mode.length ? mode : @"Âm thanh trực tiếp";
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

+ (UIImage *)tabIconNamed:(NSString *)name selected:(BOOL)selected {
    if (@available(iOS 13.0, *)) {
        NSString *sfName = selected ? @"square.grid.2x2.fill" : @"square.grid.2x2";
        if ([name isEqualToString:@"media"]) {
            sfName = selected ? @"play.circle.fill" : @"play.circle";
        } else if ([name isEqualToString:@"actions"]) {
            sfName = selected ? @"square.grid.2x2.fill" : @"square.grid.2x2";
        } else if ([name isEqualToString:@"activity"]) {
            sfName = selected ? @"bell.fill" : @"bell";
        } else if ([name isEqualToString:@"companion"]) {
            sfName = selected ? @"rectangle.stack.fill" : @"rectangle.stack";
        } else if ([name isEqualToString:@"settings"]) {
            sfName = selected ? @"gearshape.fill" : @"gearshape";
        }
        UIImageSymbolConfiguration *cfg = [UIImageSymbolConfiguration configurationWithPointSize:20.0 weight:(selected ? UIImageSymbolWeightSemibold : UIImageSymbolWeightRegular)];
        UIImage *sf = [UIImage systemImageNamed:sfName withConfiguration:cfg];
        if (!sf && [name isEqualToString:@"settings"]) {
            sf = [UIImage systemImageNamed:@"gear" withConfiguration:cfg];
        }
        if (sf) return sf;
    }

    /* Optically balanced 25x25pt Apple-grade vector tab icons for iOS 12 (paired outline vs solid) */
    CGFloat s = 25.0;
    UIGraphicsImageRendererFormat *fmt = [UIGraphicsImageRendererFormat defaultFormat];
    fmt.opaque = NO;
    UIGraphicsImageRenderer *r = [[UIGraphicsImageRenderer alloc] initWithSize:CGSizeMake(s, s) format:fmt];
    UIImage *img = [r imageWithActions:^(UIGraphicsImageRendererContext *ctx) {
        CGContextRef c = ctx.CGContext;
        [[UIColor blackColor] setStroke];
        [[UIColor blackColor] setFill];
        CGFloat lw = 1.65;

        if ([name isEqualToString:@"media"]) {
            CGRect ring = CGRectMake(2.5, 2.5, 20.0, 20.0);
            UIBezierPath *circle = [UIBezierPath bezierPathWithOvalInRect:ring];
            circle.lineWidth = lw;
            UIBezierPath *tri = [UIBezierPath bezierPath];
            [tri moveToPoint:CGPointMake(10.0, 8.2)];
            [tri addLineToPoint:CGPointMake(17.2, 12.5)];
            [tri addLineToPoint:CGPointMake(10.0, 16.8)];
            [tri closePath];
            if (selected) {
                [circle fill];
                CGContextSaveGState(c);
                CGContextSetBlendMode(c, kCGBlendModeClear);
                [tri fill];
                CGContextRestoreGState(c);
            } else {
                [circle stroke];
                [tri fill];
            }
        } else if ([name isEqualToString:@"actions"]) {
            CGRect rects[4] = {
                CGRectMake(3.0, 3.0, 8.2, 8.2),
                CGRectMake(13.8, 3.0, 8.2, 8.2),
                CGRectMake(3.0, 13.8, 8.2, 8.2),
                CGRectMake(13.8, 13.8, 8.2, 8.2)
            };
            for (int i = 0; i < 4; i++) {
                UIBezierPath *p = [UIBezierPath bezierPathWithRoundedRect:rects[i] cornerRadius:2.2];
                p.lineWidth = lw;
                if (selected) [p fill];
                else [p stroke];
            }
        } else if ([name isEqualToString:@"activity"]) {
            UIBezierPath *bell = [UIBezierPath bezierPath];
            [bell moveToPoint:CGPointMake(4.0, 17.8)];
            [bell addLineToPoint:CGPointMake(21.0, 17.8)];
            [bell addLineToPoint:CGPointMake(19.2, 15.6)];
            [bell addLineToPoint:CGPointMake(19.2, 10.6)];
            [bell addCurveToPoint:CGPointMake(12.5, 3.2) controlPoint1:CGPointMake(19.2, 6.4) controlPoint2:CGPointMake(16.4, 3.2)];
            [bell addCurveToPoint:CGPointMake(5.8, 10.6) controlPoint1:CGPointMake(8.6, 3.2) controlPoint2:CGPointMake(5.8, 6.4)];
            [bell addLineToPoint:CGPointMake(5.8, 15.6)];
            [bell closePath];
            bell.lineWidth = lw;
            bell.lineJoinStyle = kCGLineJoinRound;
            if (selected) [bell fill];
            else [bell stroke];
            UIBezierPath *clapper = [UIBezierPath bezierPathWithArcCenter:CGPointMake(12.5, 19.0) radius:2.2 startAngle:0 endAngle:M_PI clockwise:YES];
            clapper.lineWidth = lw;
            [clapper fill];
        } else if ([name isEqualToString:@"companion"]) {
            UIBezierPath *back = [UIBezierPath bezierPathWithRoundedRect:CGRectMake(5.0, 3.2, 15.0, 10.5) cornerRadius:2.0];
            back.lineWidth = lw;
            [back stroke];
            UIBezierPath *front = [UIBezierPath bezierPathWithRoundedRect:CGRectMake(3.2, 8.8, 18.6, 12.6) cornerRadius:2.2];
            front.lineWidth = lw;
            if (selected) [front fill];
            else [front stroke];
        } else {
            /* Crisp 8-tooth Apple Settings gear */
            CGFloat cx = 12.5, cy = 12.5;
            UIBezierPath *gear = [UIBezierPath bezierPath];
            const int teeth = 8;
            CGFloat rOuter = 9.8, rInner = 7.5;
            for (int i = 0; i < teeth; i++) {
                double baseAngle = (2.0 * M_PI * i) / teeth;
                double step = (2.0 * M_PI) / teeth;
                CGPoint p1 = CGPointMake(cx + rInner * cos(baseAngle - step * 0.34), cy + rInner * sin(baseAngle - step * 0.34));
                CGPoint p2 = CGPointMake(cx + rOuter * cos(baseAngle - step * 0.17), cy + rOuter * sin(baseAngle - step * 0.17));
                CGPoint p3 = CGPointMake(cx + rOuter * cos(baseAngle + step * 0.17), cy + rOuter * sin(baseAngle + step * 0.17));
                CGPoint p4 = CGPointMake(cx + rInner * cos(baseAngle + step * 0.34), cy + rInner * sin(baseAngle + step * 0.34));
                if (i == 0) [gear moveToPoint:p1];
                else [gear addLineToPoint:p1];
                [gear addLineToPoint:p2];
                [gear addLineToPoint:p3];
                [gear addLineToPoint:p4];
            }
            [gear closePath];
            gear.lineWidth = 1.5;
            gear.lineJoinStyle = kCGLineJoinRound;
            UIBezierPath *hole = [UIBezierPath bezierPathWithOvalInRect:CGRectMake(cx - 3.3, cy - 3.3, 6.6, 6.6)];
            hole.lineWidth = 1.5;
            if (selected) {
                [gear fill];
                CGContextSaveGState(c);
                CGContextSetBlendMode(c, kCGBlendModeClear);
                [hole fill];
                CGContextRestoreGState(c);
            } else {
                [gear stroke];
                [hole stroke];
            }
        }
    }];
    return [img imageWithRenderingMode:UIImageRenderingModeAlwaysTemplate];
}

+ (void)applyNativeBarAppearanceToNavigationBar:(UINavigationBar *)bar {
    if (!bar) return;
    bar.prefersLargeTitles = YES;
    bar.tintColor = [self systemTintColor];
    if (@available(iOS 13.0, *)) {
        UINavigationBarAppearance *app = [UINavigationBarAppearance new];
        [app configureWithDefaultBackground];
        bar.standardAppearance = app;
        bar.scrollEdgeAppearance = app;
        bar.compactAppearance = app;
    } else {
        bar.barStyle = UIBarStyleDefault;
        bar.translucent = YES;
    }
}

+ (void)applyNativeBarAppearanceToTabBar:(UITabBar *)bar {
    if (!bar) return;
    bar.tintColor = [self systemTintColor];
    if (@available(iOS 13.0, *)) {
        UITabBarAppearance *app = [UITabBarAppearance new];
        [app configureWithDefaultBackground];
        bar.standardAppearance = app;
#if defined(__IPHONE_15_0) && __IPHONE_OS_VERSION_MAX_ALLOWED >= __IPHONE_15_0
        if (@available(iOS 15.0, *)) {
            bar.scrollEdgeAppearance = app;
        }
#endif
    } else {
        bar.barStyle = UIBarStyleDefault;
        bar.translucent = YES;
        bar.unselectedItemTintColor = [UIColor colorWithRed:0.557 green:0.557 blue:0.576 alpha:1.0];
    }
}

@end
