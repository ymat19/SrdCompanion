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
