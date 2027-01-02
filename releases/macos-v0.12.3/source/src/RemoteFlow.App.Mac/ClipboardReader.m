#import <AppKit/AppKit.h>
#include <errno.h>
#include <signal.h>
#include <unistd.h>

// 与 StreamClipboardSyncTracker 保持相同的优先级和大小上限。仅通过匿名管道传递本次快照。
static int write_all_stdout(const uint8_t *bytes, size_t len) {
    size_t offset = 0;
    while (offset < len) {
        ssize_t n = write(STDOUT_FILENO, bytes + offset, len - offset);
        if (n > 0) {
            offset += (size_t)n;
        } else if (n < 0 && errno == EINTR) {
            continue;
        } else {
            return -1;
        }
    }
    return 0;
}

int main(void) {
    signal(SIGPIPE, SIG_IGN);
    @autoreleasepool {
        int64_t expected;
        if (isatty(STDIN_FILENO) || isatty(STDOUT_FILENO) ||
            fread(&expected, sizeof(expected), 1, stdin) != 1) return 1;
        NSPasteboard *pb = NSPasteboard.generalPasteboard;
        if (pb.changeCount != expected) return 2;

        NSMutableOrderedSet<NSString *> *paths = [NSMutableOrderedSet orderedSet];
        for (NSPasteboardItem *item in pb.pasteboardItems) {
            if (![item.types containsObject:NSPasteboardTypeFileURL]) continue;
            NSString *url = [item stringForType:NSPasteboardTypeFileURL];
            NSURL *file = url ? [NSURL URLWithString:url] : nil;
            NSURL *resolved = file.filePathURL ?: file;
            NSString *path = resolved.isFileURL ? resolved.path : nil;
            if (path.length && [path isAbsolutePath] && ![path hasPrefix:@"/.file/"])
                [paths addObject:path];
        }
        if (!paths.count && [pb.types containsObject:@"NSFilenamesPboardType"]) {
            id files = [pb propertyListForType:@"NSFilenamesPboardType"];
            if ([files isKindOfClass:NSArray.class])
                for (id path in files)
                    if ([path isKindOfClass:NSString.class] && [path isAbsolutePath]) [paths addObject:path];
        }
        NSMutableDictionary *payload = [@{@"Files":paths.array} mutableCopy];
        if (!paths.count) {
            NSArray<NSPasteboardType> *types = pb.types;
            NSString *text = [types containsObject:NSPasteboardTypeString]
                ? [pb stringForType:NSPasteboardTypeString] : nil;
            if (text.length) {
                if ([text lengthOfBytesUsingEncoding:NSUTF8StringEncoding] <= 256 * 1024)
                    payload[@"Text"] = text;
            } else {
                NSData *png = [types containsObject:NSPasteboardTypePNG]
                    ? [pb dataForType:NSPasteboardTypePNG] : nil;
                // 仅当剪贴板无有效 PNG 时才回退解码 TIFF；若 PNG 本身已超过 2MB，避免再白耗 CPU 重压大图 TIFF。
                if (png.length <= 32 && [types containsObject:NSPasteboardTypeTIFF]) {
                    NSData *tiff = [pb dataForType:NSPasteboardTypeTIFF];
                    if (tiff.length > 32 && tiff.length <= 32 * 1024 * 1024) {
                        NSBitmapImageRep *rep = [NSBitmapImageRep imageRepWithData:tiff];
                        png = [rep representationUsingType:NSBitmapImageFileTypePNG properties:@{}];
                    }
                }
                if (png.length > 32 && png.length <= 2 * 1024 * 1024)
                    payload[@"Png"] = [png base64EncodedStringWithOptions:0];
            }
        }
        if (pb.changeCount != expected) return 2;
        NSData *json = [NSJSONSerialization dataWithJSONObject:payload options:0 error:nil];
        if (!json) return 1;
        return write_all_stdout((const uint8_t *)json.bytes, (size_t)json.length) == 0 ? 0 : 1;
    }
}
