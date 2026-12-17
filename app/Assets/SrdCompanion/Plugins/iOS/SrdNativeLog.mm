#import <Foundation/Foundation.h>
#import <OSLog/OSLog.h>

// Item 68。SRD プラグインの libsmall_srd_runtime.a は、iAP2 のコマンドの送信と失敗を NSLog に出す。NSLog は統合ログに入り、
// Unity のログにも Sentry にも入らない。SrdDisplaySwitch が ELF-MN1 の機種の情報を読めなかったことを検出したときに 1 回だけ、
// このプロセスの統合ログのうち、失敗した試行の開始から検出までを OSLogStore で読み、C# のコールバックで Debug.Log に転記する。
//
// 転記するのは、subsystem が空で、formatString が "%{public}@" ではないエントリーだけである。
// - subsystem があるものは、SrdSpeech.swift の os.Logger（com.ymat19.srdcompanion。認識した文を含む）と、Apple のフレームワークのログである。
// - formatString が "%{public}@" のものは、Unity の Trampoline の LogToNSLogHandler（UnityAppController.mm）が出す Debug.Log の行である。
//   ChatdollKit の返答の文や context_id を含みうるうえに、接頭辞を付けると SentryFilter の StartsWith に一致しなくなる。
//   Unity の行は Sentry の Unity SDK が SentryFilter を通して送っているので、転記しなくても失うものは無い。
//   Unity のバージョンを上げたら、LogToNSLogHandler の書式を読み直す。

typedef void (*SrdNativeLogLineCallback)(const char* line);

static NSString* SrdNativeLog_UnityFormat = @"%{public}@";

static NSArray<NSString*>* SrdNativeLog_Read(NSDate* from, NSDate* to)
{
    NSMutableArray<NSString*>* lines = [NSMutableArray array];
    NSDate* startedAt = [NSDate date];
    NSError* error = nil;
    OSLogStore* store = [OSLogStore storeWithScope: OSLogStoreCurrentProcessIdentifier error: &error];
    if (store == nil)
    {
        [lines addObject: [NSString stringWithFormat: @"[SRD] ネイティブのログを読めなかった（storeWithScope）: %@", error]];
        return lines;
    }
    OSLogEnumerator* entries = [store entriesEnumeratorWithOptions: 0 position: [store positionWithDate: from] predicate: nil error: &error];
    if (entries == nil)
    {
        [lines addObject: [NSString stringWithFormat: @"[SRD] ネイティブのログを読めなかった（entriesEnumerator）: %@", error]];
        return lines;
    }
    NSISO8601DateFormatter* format = [NSISO8601DateFormatter new];
    format.formatOptions = NSISO8601DateFormatWithInternetDateTime | NSISO8601DateFormatWithFractionalSeconds;
    NSUInteger read = 0, withSubsystem = 0, unity = 0, transcribed = 0;
    for (OSLogEntry* entry in entries)
    {
        if ([entry.date compare: to] == NSOrderedDescending)
            break;
        if (![entry isKindOfClass: OSLogEntryLog.class])
            continue;
        OSLogEntryLog* log = (OSLogEntryLog*)entry;
        read++;
        if (log.subsystem.length > 0)
        {
            withSubsystem++;
            continue;
        }
        if ([log.formatString isEqualToString: SrdNativeLog_UnityFormat])
        {
            unity++;
            continue;
        }
        transcribed++;
        [lines addObject: [NSString stringWithFormat: @"[SRD] ネイティブのログ: %@ %@ %@", [format stringFromDate: log.date], log.sender, log.composedMessage]];
    }
    [lines addObject: [NSString stringWithFormat: @"[SRD] ネイティブのログの転記: 読んだ %lu 件、転記 %lu 件、subsystem あり %lu 件、Unity の行 %lu 件（%@ から %@）、読み出しに %.0f ms",
        (unsigned long)read, (unsigned long)transcribed, (unsigned long)withSubsystem, (unsigned long)unity,
        [format stringFromDate: from], [format stringFromDate: to], -startedAt.timeIntervalSinceNow * 1000]];
    return lines;
}

// 読み出しにかかる時間は分からないので、メインスレッドの外で読み、結果はメインキューから C# に渡す（SrdScreenDisplay.mm と同じ）。
extern "C" void SrdNativeLog_Transcribe(double fromUnix, double toUnix, SrdNativeLogLineCallback callback)
{
    NSDate* from = [NSDate dateWithTimeIntervalSince1970: fromUnix];
    NSDate* to = [NSDate dateWithTimeIntervalSince1970: toUnix];
    dispatch_async(dispatch_get_global_queue(QOS_CLASS_UTILITY, 0), ^{
        NSArray<NSString*>* lines = SrdNativeLog_Read(from, to);
        dispatch_async(dispatch_get_main_queue(), ^{
            for (NSString* line in lines)
                callback(line.UTF8String);
        });
    });
}
