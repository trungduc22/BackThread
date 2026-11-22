#import "BTTheme.h"

@implementation BTTheme

+ (UIColor *)canvasColor {
    return [UIColor colorWithRed:0.043 green:0.055 blue:0.078 alpha:1.0];
}

+ (UIColor *)surfaceColor {
    return [UIColor colorWithRed:0.078 green:0.102 blue:0.141 alpha:1.0];
}

+ (UIColor *)elevatedColor {
    return [UIColor colorWithRed:0.110 green:0.141 blue:0.196 alpha:1.0];
}

+ (UIColor *)pillColor {
    return [UIColor colorWithRed:0.145 green:0.184 blue:0.251 alpha:1.0];
}

+ (UIColor *)hairlineColor {
    return [UIColor colorWithRed:0.165 green:0.212 blue:0.286 alpha:1.0];
}

+ (UIColor *)accentTeal {
    return [UIColor colorWithRed:0.239 green:0.839 blue:0.776 alpha:1.0];
}

+ (UIColor *)accentBlue {
    return [UIColor colorWithRed:0.322 green:0.596 blue:1.000 alpha:1.0];
}

+ (UIColor *)accentAmber {
    return [UIColor colorWithRed:0.961 green:0.651 blue:0.137 alpha:1.0];
}

+ (UIColor *)accentGreen {
    return [UIColor colorWithRed:0.212 green:0.827 blue:0.486 alpha:1.0];
}

+ (UIColor *)accentRed {
    return [UIColor colorWithRed:0.941 green:0.353 blue:0.400 alpha:1.0];
}

+ (UIColor *)textPrimary {
    return [UIColor colorWithRed:0.957 green:0.969 blue:0.984 alpha:1.0];
}

+ (UIColor *)textSecondary {
    return [UIColor colorWithRed:0.604 green:0.651 blue:0.722 alpha:1.0];
}

+ (UIColor *)textMuted {
    return [UIColor colorWithRed:0.412 green:0.459 blue:0.541 alpha:1.0];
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
    button.titleLabel.font = [UIFont systemFontOfSize:13 weight:UIFontWeightSemibold];
    [button setTitleColor:[self textPrimary] forState:UIControlStateNormal];
    [button setTitleColor:[self textMuted] forState:UIControlStateDisabled];
    button.backgroundColor = [self pillColor];
    button.layer.cornerRadius = 10;
    button.layer.borderWidth = 1.0 / UIScreen.mainScreen.scale;
    button.layer.borderColor = [self hairlineColor].CGColor;
#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Wdeprecated-declarations"
    button.contentEdgeInsets = UIEdgeInsetsMake(8, 12, 8, 12);
#pragma clang diagnostic pop
    [button.heightAnchor constraintGreaterThanOrEqualToConstant:44].active = YES;
    if (target && action) {
        [button addTarget:target action:action forControlEvents:UIControlEventTouchUpInside];
    }
    return button;
}

+ (UIButton *)primaryButtonWithTitle:(NSString *)title target:(id)target action:(SEL)action {
    UIButton *button = [UIButton buttonWithType:UIButtonTypeSystem];
    [button setTitle:title forState:UIControlStateNormal];
    button.titleLabel.font = [UIFont systemFontOfSize:14 weight:UIFontWeightBold];
    [button setTitleColor:[self canvasColor] forState:UIControlStateNormal];
    [button setTitleColor:[self textMuted] forState:UIControlStateDisabled];
    button.backgroundColor = [self accentTeal];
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

+ (UIView *)cardView {
    UIView *view = [UIView new];
    view.backgroundColor = [self surfaceColor];
    view.layer.cornerRadius = 12;
    view.layer.borderWidth = 1.0 / UIScreen.mainScreen.scale;
    view.layer.borderColor = [self hairlineColor].CGColor;
    return view;
}

+ (void)styleChipLabel:(UILabel *)label accent:(UIColor *)accent {
    label.font = [UIFont systemFontOfSize:11 weight:UIFontWeightBold];
    label.textColor = accent;
    label.backgroundColor = [accent colorWithAlphaComponent:0.15];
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
    if ([mode isEqualToString:@"DirectInternet"]) return @"Mode A · Direct Wi-Fi";
    if ([mode isEqualToString:@"BufferedUsb"]) return @"Mode B · Buffered USB";
    if ([mode isEqualToString:@"LivePcm"]) return @"Mode C · Live USB PCM";
    if ([mode isEqualToString:@"RemoteControl"]) return @"Mode D · Remote Control";
    return mode.length ? mode : @"Mode C · Live USB PCM";
}

+ (NSString *)displayOwnerName:(NSString *)owner stage:(NSString *)stage {
    if ([owner isEqualToString:@"iPhoneOwned"] || [stage isEqualToString:@"confirmed"]) return @"Independent on iPhone";
    if ([owner isEqualToString:@"TransferPending"] || [stage isEqualToString:@"connecting"] || [stage isEqualToString:@"buffering"]) return @"Handing off...";
    if ([owner isEqualToString:@"TransferFailed"] || [stage isEqualToString:@"failed"]) return @"Handoff failed · Windows kept";
    if ([owner isEqualToString:@"ReturningToWindows"]) return @"Returning to Windows";
    return @"Windows Host Active";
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
            /* settings / gear ring */
            CGContextAddEllipseInRect(c, CGRectMake(s * 0.24, s * 0.24, s * 0.52, s * 0.52));
            CGContextStrokePath(c);
            CGContextFillEllipseInRect(c, CGRectMake(s * 0.41, s * 0.41, s * 0.18, s * 0.18));
        }
    }];
    return [img imageWithRenderingMode:UIImageRenderingModeAlwaysTemplate];
}

@end
