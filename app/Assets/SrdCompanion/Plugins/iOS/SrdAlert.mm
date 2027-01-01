#import <UIKit/UIKit.h>
#include "Unity/UnityInterface.h"

// Item 68。CompanionScreen が、ELF-MN1 の機種の情報を読めなかったプロセスで、アプリの開きなおしを知らせるアラート。
// CompanionScreen のほかの UI と同じ App UI の AlertDialog にしないのは、既定の設定では iOS のアラートと並べて見劣りし
// （幅がほぼ全幅、題の下の区切り線、右下の小さな OK）、外観の値を USS で変えると自作になるためである。
// UIAlertController は UIKit が描画するので、Linux の Unity Editor の再生モードには出ない。

static __weak UIAlertController* srdShownAlert;

extern "C" void SrdAlert_Show(const char* title, const char* message)
{
    NSString* titleText = [NSString stringWithUTF8String: title];
    NSString* messageText = [NSString stringWithUTF8String: message];
    dispatch_async(dispatch_get_main_queue(), ^{
        UIAlertController* alert = [UIAlertController alertControllerWithTitle: titleText message: messageText preferredStyle: UIAlertControllerStyleAlert];
        [alert addAction: [UIAlertAction actionWithTitle: @"OK" style: UIAlertActionStyleDefault handler: nil]];
        // presentViewController は、ほかの画面を表示中の ViewController から呼ぶと表示されないので、表示中の先頭から出す。
        UIViewController* presenter = UnityGetGLViewController();
        while (presenter.presentedViewController != nil)
            presenter = presenter.presentedViewController;
        [presenter presentViewController: alert animated: YES completion: nil];
        srdShownAlert = alert;
    });
}

// 原因が無くなったときに、OK を待たずに閉じる。
extern "C" void SrdAlert_Hide()
{
    dispatch_async(dispatch_get_main_queue(), ^{
        [srdShownAlert.presentingViewController dismissViewControllerAnimated: YES completion: nil];
        srdShownAlert = nil;
    });
}
