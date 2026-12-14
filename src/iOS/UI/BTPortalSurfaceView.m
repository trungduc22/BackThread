#import "BTPortalSurfaceView.h"
#import "BTTheme.h"

@implementation BTPortalSurfaceView {
    CALayer *_frameLayer;
    UILabel *_emptyLabel;
    CGSize _lastImageSize;
}

- (instancetype)initWithFrame:(CGRect)frame {
    self = [super initWithFrame:frame];
    if (self) {
        self.backgroundColor = [UIColor colorWithWhite:0.06 alpha:1.0];
        self.layer.cornerRadius = 12.0;
        self.layer.borderWidth = 1.0;
        self.layer.borderColor = [UIColor colorWithWhite:1.0 alpha:0.14].CGColor;
        self.clipsToBounds = YES;
        self.userInteractionEnabled = YES;

        _frameLayer = [CALayer layer];
        _frameLayer.contentsGravity = kCAGravityResizeAspect;
        _frameLayer.actions = @{@"contents": [NSNull null], @"bounds": [NSNull null], @"position": [NSNull null]};
        [self.layer addSublayer:_frameLayer];

        _emptyLabel = [BTTheme labelWithSize:12.5 weight:UIFontWeightMedium color:[BTTheme textSecondary]];
        _emptyLabel.text = @"Waiting for Off-Screen Window Portal stream…";
        _emptyLabel.textAlignment = NSTextAlignmentCenter;
        _emptyLabel.numberOfLines = 2;
        _emptyLabel.translatesAutoresizingMaskIntoConstraints = NO;
        [self addSubview:_emptyLabel];
        [NSLayoutConstraint activateConstraints:@[
            [_emptyLabel.centerXAnchor constraintEqualToAnchor:self.centerXAnchor],
            [_emptyLabel.centerYAnchor constraintEqualToAnchor:self.centerYAnchor],
            [_emptyLabel.leadingAnchor constraintGreaterThanOrEqualToAnchor:self.leadingAnchor constant:16],
            [_emptyLabel.trailingAnchor constraintLessThanOrEqualToAnchor:self.trailingAnchor constant:-16]
        ]];

        UITapGestureRecognizer *tap = [[UITapGestureRecognizer alloc] initWithTarget:self action:@selector(handleTap:)];
        [self addGestureRecognizer:tap];

        UILongPressGestureRecognizer *longPress = [[UILongPressGestureRecognizer alloc] initWithTarget:self action:@selector(handleLongPress:)];
        longPress.minimumPressDuration = 0.45;
        [self addGestureRecognizer:longPress];

        UIPanGestureRecognizer *scrollPan = [[UIPanGestureRecognizer alloc] initWithTarget:self action:@selector(handleScrollPan:)];
        scrollPan.minimumNumberOfTouches = 2;
        scrollPan.maximumNumberOfTouches = 2;
        [self addGestureRecognizer:scrollPan];
    }
    return self;
}

- (void)layoutSubviews {
    [super layoutSubviews];
    _frameLayer.frame = self.bounds;
}

- (void)updateFrameWithJpegData:(NSData *)jpegData width:(uint16_t)width height:(uint16_t)height {
    if (jpegData.length == 0) return;
    UIImage *img = [UIImage imageWithData:jpegData];
    if (!img || !img.CGImage) return;
    CGSize sz = (width > 0 && height > 0) ? CGSizeMake(width, height) : img.size;
    dispatch_async(dispatch_get_main_queue(), ^{
        self->_lastImageSize = sz;
        self->_frameLayer.contents = (__bridge id)img.CGImage;
        self->_emptyLabel.hidden = YES;
    });
}

- (void)clearFrame {
    _frameLayer.contents = nil;
    _emptyLabel.hidden = NO;
}

- (void)setFullBleed:(BOOL)fullBleed {
    self.layer.cornerRadius = fullBleed ? 0.0 : 12.0;
    self.layer.borderWidth = fullBleed ? 0.0 : 1.0;
}

- (CGPoint)normalizedPointForViewPoint:(CGPoint)pt {
    CGRect bounds = self.bounds;
    if (bounds.size.width <= 1.0 || bounds.size.height <= 1.0) return CGPointMake(0.5, 0.5);

    CGRect imgRect = bounds;
    if (_lastImageSize.width > 1.0 && _lastImageSize.height > 1.0) {
        CGFloat sx = bounds.size.width / _lastImageSize.width;
        CGFloat sy = bounds.size.height / _lastImageSize.height;
        CGFloat s = MIN(sx, sy);
        CGFloat w = _lastImageSize.width * s;
        CGFloat h = _lastImageSize.height * s;
        imgRect = CGRectMake((bounds.size.width - w) * 0.5, (bounds.size.height - h) * 0.5, w, h);
    }
    double nx = (pt.x - imgRect.origin.x) / MAX(1.0, imgRect.size.width);
    double ny = (pt.y - imgRect.origin.y) / MAX(1.0, imgRect.size.height);
    nx = MAX(0.0, MIN(1.0, nx));
    ny = MAX(0.0, MIN(1.0, ny));
    return CGPointMake(nx, ny);
}

- (void)handleTap:(UITapGestureRecognizer *)gr {
    if (gr.state != UIGestureRecognizerStateEnded || !self.onPortalTouch || !self.windowId.length) return;
    CGPoint n = [self normalizedPointForViewPoint:[gr locationInView:self]];
    self.onPortalTouch(self.windowId, @"tap", n.x, n.y, 0.0);
}

- (void)handleLongPress:(UILongPressGestureRecognizer *)gr {
    if (gr.state != UIGestureRecognizerStateBegan || !self.onPortalTouch || !self.windowId.length) return;
    CGPoint n = [self normalizedPointForViewPoint:[gr locationInView:self]];
    self.onPortalTouch(self.windowId, @"right_click", n.x, n.y, 0.0);
}

- (void)handleScrollPan:(UIPanGestureRecognizer *)gr {
    if (!self.onPortalTouch || !self.windowId.length) return;
    if (gr.state == UIGestureRecognizerStateChanged) {
        CGPoint trans = [gr translationInView:self];
        [gr setTranslation:CGPointZero inView:self];
        if (fabs(trans.y) >= 4.0) {
            CGPoint n = [self normalizedPointForViewPoint:[gr locationInView:self]];
            double dy = (trans.y > 0 ? 1.0 : -1.0);
            self.onPortalTouch(self.windowId, @"scroll", n.x, n.y, dy);
        }
    }
}

@end
