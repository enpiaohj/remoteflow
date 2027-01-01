#import <AppKit/AppKit.h>
#include <unistd.h>

// 与 StreamClipboardSyncTracker 保持相同的优先级和大小上限。仅通过匿名管道传递本次快照。
int main(void) {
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
            if (file.isFileURL && file.path.length) [paths addObject:file.path];
        }
        if (!paths.count && [pb.types containsObject:@"NSFilenamesPboardType"]) {
            id files = [pb propertyListForType:@"NSFilenamesPboardType"];
            if ([files isKindOfClass:NSArray.class])
                for (id path in files)
                    if ([path isKindOfClass:NSString.class] && [path isAbsolutePath]) [paths addObject:path];
        }
        NSMutableDictionary *payload = [@{@"Files":paths.array} mutableCopy];
        if (!paths.count) {
            NSString *text = [pb.types containsObject:NSPasteboardTypeString]
                ? [pb stringForType:NSPasteboardTypeString] : nil;
            if (text.length) {
                if ([text lengthOfBytesUsingEncoding:NSUTF8StringEncoding] <= 256 * 1024)
                    payload[@"Text"] = text;
            } else {
                NSData *png = [pb dataForType:NSPasteboardTypePNG];
                if (png.length <= 32 || png.length > 2 * 1024 * 1024) {
                    NSData *tiff = [pb dataForType:NSPasteboardTypeTIFF];
                    if (tiff.length > 32) {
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
        [NSFileHandle.fileHandleWithStandardOutput writeData:json];
        return 0;
    }
}
