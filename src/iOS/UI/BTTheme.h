#import <UIKit/UIKit.h>

NS_ASSUME_NONNULL_BEGIN

@interface BTTheme : NSObject
+ (UIColor *)canvasColor;
+ (UIColor *)groupedBackgroundColor;
+ (UIColor *)surfaceColor;
+ (UIColor *)elevatedColor;
+ (UIColor *)pillColor;
+ (UIColor *)hairlineColor;
+ (UIColor *)systemTintColor;
+ (UIColor *)accentTeal;
+ (UIColor *)accentBlue;
+ (UIColor *)accentAmber;
+ (UIColor *)accentGreen;
+ (UIColor *)accentRed;
+ (UIColor *)textPrimary;
+ (UIColor *)textSecondary;
+ (UIColor *)textMuted;

+ (UIFont *)dynamicFontForTextStyle:(UIFontTextStyle)style
                             weight:(UIFontWeight)weight
                       maxPointSize:(CGFloat)maxPointSize;
+ (UILabel *)labelWithSize:(CGFloat)size weight:(UIFontWeight)weight color:(UIColor *)color;
+ (UIButton *)pillButtonWithTitle:(NSString *)title target:(id)target action:(SEL)action;
+ (UIButton *)compactPillButtonWithTitle:(NSString *)title target:(id)target action:(SEL)action;
+ (UIButton *)primaryButtonWithTitle:(NSString *)title target:(id)target action:(SEL)action;
+ (UIView *)cardView;
+ (UIView *)nativeBlurBackgroundWithCornerRadius:(CGFloat)cornerRadius darker:(BOOL)darker;
+ (void)styleChipLabel:(UILabel *)label accent:(UIColor *)accent;
+ (NSString *)formatDuration:(double)seconds;
+ (NSString *)displayModeName:(NSString *)mode;
+ (NSString *)displayOwnerName:(NSString *)owner stage:(NSString *)stage;
+ (UIImage *)glyphNamed:(NSString *)name size:(CGFloat)size;
+ (UIImage *)symbolNamed:(NSString *)name size:(CGFloat)size;
+ (UIImage *)tabIconNamed:(NSString *)name selected:(BOOL)selected;
+ (void)applyNativeBarAppearanceToNavigationBar:(UINavigationBar *)bar;
+ (void)applyNativeBarAppearanceToTabBar:(UITabBar *)bar;
@end

NS_ASSUME_NONNULL_END
