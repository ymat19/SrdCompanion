#import <UIKit/UIKit.h>

// Item 40。SrdXrInit が 6（[UIScreen screens].count < 2）と 8（[UIScreen screens][1].nativeBounds が 1920x1080 でも
// 3840x2160 でもない）のどちらで失敗したかを、ログで見分けるための値。6 と 8 の条件は、SRD プラグイン v3.0.0.11040 の
// iOS 用 libsmall_srd_runtime.a を逆アセンブルして読んだもので、Sony の文書には無い。
// UIScreen.screens と UIScreenDidConnectNotification などは Apple が deprecated にしているが、ネイティブが判定に使うのが
// [UIScreen screens] なので、UIWindowScene などの後継の API には替えない（替えると、ネイティブが読んだ値と比べられない）。
// 値を読んだ時刻と、ネイティブが SrdXrInit で読んだ時刻はずれるので、試行の間に画面が変わったかも残す。

static NSMutableArray<NSString*>* srdScreenNotices;
static NSTimeInterval srdScreenAttemptStartedAt;

@interface SrdScreenLog : NSObject
@end

@implementation SrdScreenLog

+ (void)load
{
    srdScreenNotices = [NSMutableArray array];
    // queue: nil のブロックは、通知を出したスレッドで動く。UIKit がどのスレッドで出すかは Apple の文書に無いので、lock を取る。
    for (NSNotificationName name in @[UIScreenDidConnectNotification, UIScreenDidDisconnectNotification, UIScreenModeDidChangeNotification])
    {
        [NSNotificationCenter.defaultCenter addObserverForName: name object: nil queue: nil usingBlock: ^(NSNotification* notification) {
            NSTimeInterval elapsed = NSProcessInfo.processInfo.systemUptime - srdScreenAttemptStartedAt;
            @synchronized (srdScreenNotices)
            {
                [srdScreenNotices addObject: [NSString stringWithFormat: @"%@ +%.0fms", notification.name, elapsed * 1000]];
            }
        }];
    }
}

@end

extern "C" void SrdScreen_BeginAttempt()
{
    @synchronized (srdScreenNotices)
    {
        [srdScreenNotices removeAllObjects];
        srdScreenAttemptStartedAt = NSProcessInfo.processInfo.systemUptime;
    }
}

static NSString* SrdScreen_Size(UIScreenMode* mode)
{
    return mode == nil ? @"nil" : [NSString stringWithFormat: @"%.0fx%.0f", mode.size.width, mode.size.height];
}

// 戻り値は、C# のマーシャラーが free で解放する。
extern "C" const char* SrdScreen_Describe()
{
    NSArray<UIScreen*>* screens = UIScreen.screens;
    NSMutableArray<NSString*>* bounds = [NSMutableArray array];
    for (NSUInteger i = 0; i < screens.count; i++)
    {
        UIScreen* screen = screens[i];
        CGRect native = screen.nativeBounds;
        // availableModes は、同じ size で pixelAspectRatio だけが違うモードを含みうるので、size が重なる分は 1 つにする。
        NSMutableOrderedSet<NSString*>* modes = [NSMutableOrderedSet orderedSet];
        for (UIScreenMode* mode in screen.availableModes) [modes addObject: SrdScreen_Size(mode)];
        [bounds addObject: [NSString stringWithFormat: @"%lu: %.0fx%.0f current %@ preferred %@ available %@", (unsigned long)i,
            native.size.width, native.size.height, SrdScreen_Size(screen.currentMode), SrdScreen_Size(screen.preferredMode),
            [modes.array componentsJoinedByString: @" "]]];
    }
    NSString* notices;
    @synchronized (srdScreenNotices)
    {
        notices = srdScreenNotices.count == 0 ? @"なし" : [srdScreenNotices componentsJoinedByString: @"、"];
    }
    NSString* text = [NSString stringWithFormat: @"UIScreen: count %lu [%@]、試行中の通知: %@",
        (unsigned long)screens.count, [bounds componentsJoinedByString: @"、"], notices];
    return strdup(text.UTF8String);
}

static BOOL SrdScreen_Supported(CGSize size)
{
    return CGSizeEqualToSize(size, CGSizeMake(1920, 1080)) || CGSizeEqualToSize(size, CGSizeMake(3840, 2160));
}

// SrdXrInit が 8 を返す条件と同じ。
extern "C" int SrdScreen_IsLowResolution()
{
    NSArray<UIScreen*>* screens = UIScreen.screens;
    return screens.count >= 2 && !SrdScreen_Supported(screens[1].nativeBounds.size) ? 1 : 0;
}

// 画面のモードを選び直す。ビルド 591 と 797 で、ELF-MN1 が 1280x800 までのモードしか返さず、リトライでは直らなかった。
// iOS に、外部の画面との接続をやり直す公開の API は無い（UIScreen と UIWindowScene の文書）。アプリが画面に働きかけられるのは
// currentMode だけなので、別のモードに替えて戻し、iOS に画面の設定をやり直させる。これで直るかは分からない（実機で再現できない）ので、
// 前後の値を「接続の失敗の詳細」の行で比べる。対応するモードが一覧にあれば、それを選ぶ。
// 戻り値は、C# のマーシャラーが free で解放する。
extern "C" const char* SrdScreen_RenewMode()
{
    NSArray<UIScreen*>* screens = UIScreen.screens;
    if (screens.count < 2) return strdup("画面が無い");
    UIScreen* screen = screens[1];
    UIScreenMode* supported = nil;
    UIScreenMode* other = nil;
    for (UIScreenMode* mode in screen.availableModes)
    {
        if (SrdScreen_Supported(mode.size) && (supported == nil || mode.size.width > supported.size.width)) supported = mode;
        if (!CGSizeEqualToSize(mode.size, screen.currentMode.size)) other = mode;
    }
    if (supported != nil)
    {
        screen.currentMode = supported;
        return strdup([NSString stringWithFormat: @"対応するモード %@ を選んだ", SrdScreen_Size(supported)].UTF8String);
    }
    if (other == nil) return strdup("ほかのモードが無い");
    screen.currentMode = other;
    // 次のリトライ（最短で 1 秒後）までに戻す。
    dispatch_after(dispatch_time(DISPATCH_TIME_NOW, (int64_t)(0.3 * NSEC_PER_SEC)), dispatch_get_main_queue(), ^{
        // この間に、対応するモードが選ばれていたら、上書きしない。
        if ([UIScreen.screens containsObject: screen] && CGSizeEqualToSize(screen.currentMode.size, other.size))
            screen.currentMode = screen.preferredMode;
    });
    return strdup([NSString stringWithFormat: @"%@ に替えて、0.3 秒後に既定のモードへ戻す", SrdScreen_Size(other)].UTF8String);
}
