#import <UIKit/UIKit.h>
#include "AppDelegateListener.h"

// Item 42。iOS がアプリを起動したきっかけを、起動時のログ（StartupLog）に 1 行出すための値。launchOptions は起動の
// 処理の中でしか読めないので、Unity の AppDelegateListener（applicationWillFinishLaunchingWithOptions:。通知の userInfo が
// launchOptions）の通知で読む。登録は willFinishLaunchingWithOptions より前に要るので、+load で行う（Unity の
// IMPL_APP_CONTROLLER_SUBCLASS と同じ時点）。値はキーの名前だけにする（URL などの値は個人の情報を含みうる）。
// ELF-MN1 による起動でどのキーが入るかは、Apple の文書（UIApplication.LaunchOptionsKey）にも SRD プラグインの文書にも無い。

static NSString* srdLaunchReason = @"applicationWillFinishLaunchingWithOptions: が呼ばれていない";

@interface SrdLaunchReason : NSObject<AppDelegateListener>
@end

@implementation SrdLaunchReason

+ (void)load
{
    static SrdLaunchReason* listener;
    listener = [SrdLaunchReason new];
    UnityRegisterAppDelegateListener(listener);
}

- (void)applicationWillFinishLaunchingWithOptions:(NSNotification*)notification
{
    NSMutableArray<NSString*>* keys = [NSMutableArray array];
    for (id key in notification.userInfo)
        [keys addObject: [key description]];
    [keys sortUsingSelector: @selector(compare:)];
    NSString* state;
    switch (UIApplication.sharedApplication.applicationState)
    {
        case UIApplicationStateActive: state = @"active"; break;
        case UIApplicationStateInactive: state = @"inactive"; break;
        case UIApplicationStateBackground: state = @"background"; break;
        default: state = [NSString stringWithFormat: @"%ld", (long)UIApplication.sharedApplication.applicationState]; break;
    }
    srdLaunchReason = [NSString stringWithFormat: @"launchOptions のキー [%@]、applicationState %@", [keys componentsJoinedByString: @","], state];
}

@end

// 戻り値は、C# のマーシャラーが free で解放する。
extern "C" const char* SrdLaunch_Reason()
{
    return strdup(srdLaunchReason.UTF8String);
}
