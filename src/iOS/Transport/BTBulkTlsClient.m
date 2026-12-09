#import "BTBulkTlsClient.h"
#import "BTWifiClient.h"
#import "../../Shared/Protocol/bt_wire.h"

#import <CommonCrypto/CommonDigest.h>
#import <CommonCrypto/CommonHMAC.h>
#import <Security/Security.h>

static const uint8_t kBTBulkKindData = 0x01;
static const uint8_t kBTBulkKindEnd = 0x02;
static const uint8_t kBTBulkKindError = 0x03;
static const uint8_t kBTBulkKindDirEntry = 0x10;
static const uint8_t kBTBulkKindFileBegin = 0x11;
static const uint8_t kBTBulkKindFileEnd = 0x12;
static const NSUInteger kBTBulkChunkSize = 65536u;
static const uint32_t kBTBulkMaxChunkSize = 262144u;

@implementation BTBulkTlsClient

static NSError *BTBulkError(NSInteger code, NSString *msg) {
    return [NSError errorWithDomain:@"BackThread.BulkTLS" code:code userInfo:@{NSLocalizedDescriptionKey: msg ?: @"Bulk TLS error"}];
}

static NSString *BTBulkHex(const uint8_t *bytes, size_t len) {
    NSMutableString *out = [NSMutableString stringWithCapacity:len * 2];
    for (size_t i = 0; i < len; i++) {
        [out appendFormat:@"%02x", bytes[i]];
    }
    return out;
}

static NSString *BTBulkProof(NSData *key, NSString *role, NSString *serverNonce, NSString *clientNonce) {
    NSData *text = [[NSString stringWithFormat:@"BTH1:%@:%@:%@", role, serverNonce, clientNonce] dataUsingEncoding:NSASCIIStringEncoding];
    uint8_t digest[CC_SHA256_DIGEST_LENGTH];
    CCHmac(kCCHmacAlgSHA256, key.bytes, key.length, text.bytes, text.length, digest);
    return BTBulkHex(digest, sizeof(digest));
}

static BOOL BTBulkConstEqual(NSString *a, NSString *b) {
    if (![a isKindOfClass:NSString.class] || ![b isKindOfClass:NSString.class] || a.length != b.length) return NO;
    NSData *da = [a dataUsingEncoding:NSASCIIStringEncoding];
    NSData *db = [b dataUsingEncoding:NSASCIIStringEncoding];
    if (!da || !db) return NO;
    uint8_t diff = 0;
    for (NSUInteger i = 0; i < da.length; i++) {
        diff |= ((const uint8_t *)da.bytes)[i] ^ ((const uint8_t *)db.bytes)[i];
    }
    return diff == 0;
}

static uint32_t BTBulkReadU32LE(const uint8_t *p) {
    return (uint32_t)p[0] | ((uint32_t)p[1] << 8) | ((uint32_t)p[2] << 16) | ((uint32_t)p[3] << 24);
}

static uint64_t BTBulkReadU64LE(const uint8_t *p) {
    uint64_t v = 0;
    for (int i = 0; i < 8; i++) {
        v |= ((uint64_t)p[i]) << (8 * i);
    }
    return v;
}

static BOOL BTBulkWriteWireMessage(BTTlsStream *stream, NSString *type, NSDictionary *body, NSString * _Nullable msgId) {
    NSMutableDictionary *env = [@{@"type": type, @"body": body ?: @{}} mutableCopy];
    if (msgId) env[@"id"] = msgId;
    NSData *payload = [NSJSONSerialization dataWithJSONObject:env options:0 error:nil];
    if (!payload || payload.length > 65536u) return NO;

    uint8_t hdr[BT_HEADER_SIZE];
    BTHeader h = {(uint32_t)payload.length, 1u, 1u, 0ULL};
    if (bt_header_encode(hdr, &h) != 0) return NO;
    return [stream writeBytes:hdr length:sizeof(hdr) timeout:15.0] &&
           [stream writeBytes:payload.bytes length:payload.length timeout:15.0];
}

static NSDictionary * _Nullable BTBulkReadWireMessage(BTTlsStream *stream) {
    uint8_t hdr[BT_HEADER_SIZE];
    if (![stream readExact:hdr length:sizeof(hdr) timeout:20.0]) return nil;
    BTHeader h;
    if (bt_header_decode(hdr, &h) != 0 || h.channel != 1u || h.length == 0 || h.length > 65536u) return nil;
    NSMutableData *payload = [NSMutableData dataWithLength:h.length];
    if (![stream readExact:payload.mutableBytes length:h.length timeout:20.0]) return nil;
    id obj = [NSJSONSerialization JSONObjectWithData:payload options:0 error:nil];
    return [obj isKindOfClass:NSDictionary.class] ? obj : nil;
}

static BOOL BTBulkReadPacket(BTTlsStream *stream, uint8_t *kindOut, NSData * _Nullable * _Nonnull payloadOut) {
    uint8_t hdr[5];
    if (![stream readExact:hdr length:5 timeout:30.0]) return NO;
    uint8_t kind = hdr[0];
    uint32_t len = BTBulkReadU32LE(hdr + 1);
    if (len > kBTBulkMaxChunkSize) return NO;
    NSMutableData *payload = len > 0 ? [NSMutableData dataWithLength:len] : [NSMutableData data];
    if (len > 0 && ![stream readExact:payload.mutableBytes length:len timeout:30.0]) return NO;
    *kindOut = kind;
    *payloadOut = payload;
    return YES;
}

static BOOL BTBulkWritePacket(BTTlsStream *stream, uint8_t kind, const void * _Nullable bytes, NSUInteger length) {
    if (length > kBTBulkMaxChunkSize) return NO;
    uint8_t hdr[5];
    hdr[0] = kind;
    hdr[1] = (uint8_t)(length & 0xFFu);
    hdr[2] = (uint8_t)((length >> 8) & 0xFFu);
    hdr[3] = (uint8_t)((length >> 16) & 0xFFu);
    hdr[4] = (uint8_t)((length >> 24) & 0xFFu);
    if (![stream writeBytes:hdr length:5 timeout:30.0]) return NO;
    if (length > 0 && bytes != NULL) {
        return [stream writeBytes:bytes length:length timeout:30.0];
    }
    return YES;
}

+ (nullable NSString *)sanitizeItemName:(NSString *)rawName {
    NSString *trimmed = [(rawName ?: @"") stringByTrimmingCharactersInSet:NSCharacterSet.whitespaceAndNewlineCharacterSet];
    if (trimmed.length == 0 || trimmed.length > 240) return nil;
    if ([trimmed isEqualToString:@"."] || [trimmed isEqualToString:@".."] ||
        [trimmed hasSuffix:@"."] || [trimmed hasSuffix:@" "]) {
        return nil;
    }
    if ([trimmed containsString:@"/"] || [trimmed containsString:@"\\"]) return nil;
    for (NSUInteger i = 0; i < trimmed.length; i++) {
        unichar c = [trimmed characterAtIndex:i];
        if (c < 0x20 || c == '<' || c == '>' || c == '"' || c == '|' || c == '?' || c == '*' || c == ':') {
            return nil;
        }
    }
    NSString *stem = [[[trimmed componentsSeparatedByString:@"."] firstObject] uppercaseString];
    NSSet *reserved = [NSSet setWithObjects:@"CON", @"PRN", @"AUX", @"NUL",
                       @"COM1", @"COM2", @"COM3", @"COM4", @"COM5", @"COM6", @"COM7", @"COM8", @"COM9",
                       @"LPT1", @"LPT2", @"LPT3", @"LPT4", @"LPT5", @"LPT6", @"LPT7", @"LPT8", @"LPT9", nil];
    if ([reserved containsObject:stem]) return nil;
    return trimmed;
}

static NSString * _Nullable BTBulkResolveRelativeUnderRoot(NSString *rootPath, NSString *relPath) {
    if (!relPath.length) return nil;
    NSArray<NSString *> *parts = [relPath componentsSeparatedByCharactersInSet:[NSCharacterSet characterSetWithCharactersInString:@"/\\"]];
    if (parts.count == 0) return nil;
    NSMutableArray<NSString *> *clean = [NSMutableArray arrayWithCapacity:parts.count];
    for (NSString *part in parts) {
        NSString *safe = [BTBulkTlsClient sanitizeItemName:part];
        if (!safe) return nil;
        [clean addObject:safe];
    }
    NSString *joined = [rootPath stringByAppendingPathComponent:[NSString pathWithComponents:clean]];
    NSString *stdRoot = [rootPath stringByStandardizingPath];
    NSString *stdJoined = [joined stringByStandardizingPath];
    if (![stdJoined hasPrefix:[stdRoot stringByAppendingString:@"/"]]) return nil;
    return joined;
}

+ (nullable BTTlsStream *)openAuthenticatedBulkStreamWithWifiClient:(BTWifiClient *)wifiClient
                                                     candidateHosts:(NSArray<NSString *> *)hosts
                                                           bulkPort:(uint16_t)bulkPort
                                                        fingerprint:(NSString *)fingerprintHex
                                                         sessionKey:(NSData *)sessionKey
                                                           deviceId:(NSString *)deviceId
                                                         deviceName:(NSString *)deviceName
                                                              error:(NSError **)error {
    if (!wifiClient || sessionKey.length != 32 || !fingerprintHex.length || bulkPort == 0) {
        if (error) *error = BTBulkError(1, @"Missing Bulk TLS peer parameters");
        return nil;
    }

    NSError *lastErr = nil;
    BTTlsStream *stream = nil;
    for (NSString *host in hosts) {
        if (![host isKindOfClass:NSString.class] || !host.length) continue;
        stream = [wifiClient connectToHost:host port:bulkPort fingerprint:fingerprintHex timeout:8.0 error:&lastErr];
        if (stream) break;
    }
    if (!stream) {
        if (error) *error = lastErr ?: BTBulkError(2, @"Unable to connect to Bulk TLS host");
        return nil;
    }

    uint8_t rnd[32];
    if (SecRandomCopyBytes(kSecRandomDefault, sizeof(rnd), rnd) != errSecSuccess) {
        [stream close];
        if (error) *error = BTBulkError(3, @"RNG failure");
        return nil;
    }
    NSString *serverNonce = BTBulkHex(rnd, sizeof(rnd));
    if (!BTBulkWriteWireMessage(stream, @"auth.challenge", @{
        @"serverNonce": serverNonce,
        @"deviceId": deviceId ?: @"iphone",
        @"deviceName": deviceName ?: @"iPhone",
        @"deviceKind": @"ios"
    }, nil)) {
        [stream close];
        if (error) *error = BTBulkError(4, @"Failed writing Bulk TLS auth challenge");
        return nil;
    }

    NSDictionary *resp = BTBulkReadWireMessage(stream);
    NSDictionary *respBody = resp[@"body"];
    NSString *clientNonce = [respBody[@"clientNonce"] isKindOfClass:NSString.class] ? respBody[@"clientNonce"] : nil;
    NSString *hostProof = [respBody[@"proof"] isKindOfClass:NSString.class] ? respBody[@"proof"] : nil;
    if (![resp[@"type"] isEqualToString:@"auth.response"] || clientNonce.length != 64 ||
        !BTBulkConstEqual(hostProof, BTBulkProof(sessionKey, @"host", serverNonce, clientNonce))) {
        [stream close];
        if (error) *error = BTBulkError(5, @"Bulk TLS host HMAC proof mismatch");
        return nil;
    }

    NSString *agentProof = BTBulkProof(sessionKey, @"agent", serverNonce, clientNonce);
    if (!BTBulkWriteWireMessage(stream, @"auth.ok", @{@"proof": agentProof, @"protocol": @1}, nil)) {
        [stream close];
        if (error) *error = BTBulkError(6, @"Failed writing Bulk TLS auth.ok");
        return nil;
    }
    return stream;
}

+ (nullable NSString *)pullItemWithWifiClient:(BTWifiClient *)wifiClient
                               candidateHosts:(NSArray<NSString *> *)hosts
                                     bulkPort:(uint16_t)bulkPort
                                  fingerprint:(NSString *)fingerprintHex
                                   sessionKey:(NSData *)sessionKey
                                     deviceId:(NSString *)deviceId
                                   deviceName:(NSString *)deviceName
                                   transferId:(NSString *)transferId
                                    itemIndex:(NSInteger)itemIndex
                                  isDirectory:(BOOL)isDirectory
                              destinationPath:(NSString *)destinationPath
                                     progress:(void (^)(uint64_t))progress
                                        error:(NSError **)error {
    BTTlsStream *stream = [self openAuthenticatedBulkStreamWithWifiClient:wifiClient
                                                          candidateHosts:hosts
                                                                bulkPort:bulkPort
                                                             fingerprint:fingerprintHex
                                                              sessionKey:sessionKey
                                                                deviceId:deviceId
                                                              deviceName:deviceName
                                                                   error:error];
    if (!stream) return nil;

    NSString *reqId = [[[NSUUID UUID] UUIDString] stringByReplacingOccurrencesOfString:@"-" withString:@""].lowercaseString;
    if (!BTBulkWriteWireMessage(stream, @"bulk.pull", @{
        @"transferId": transferId ?: @"",
        @"itemIndex": @(itemIndex)
    }, reqId)) {
        [stream close];
        if (error) *error = BTBulkError(7, @"Failed sending bulk.pull");
        return nil;
    }

    NSDictionary *reply = BTBulkReadWireMessage(stream);
    if (![reply[@"type"] isEqualToString:@"bulk.ready"]) {
        NSString *msg = [reply[@"body"][@"error"] isKindOfClass:NSString.class] ? reply[@"body"][@"error"] : @"Bulk pull rejected";
        [stream close];
        if (error) *error = BTBulkError(8, msg);
        return nil;
    }

    NSString *resultSha = isDirectory
        ? [self receiveDirectoryStream:stream toPath:destinationPath progress:progress error:error]
        : [self receiveFileStream:stream toPath:destinationPath progress:progress error:error];
    [stream close];
    return resultSha;
}

+ (nullable NSString *)receiveFileStream:(BTTlsStream *)stream
                                  toPath:(NSString *)destinationPath
                                progress:(void (^)(uint64_t))progress
                                   error:(NSError **)error {
    NSFileManager *fm = [NSFileManager defaultManager];
    NSString *parent = [destinationPath stringByDeletingLastPathComponent];
    [fm createDirectoryAtPath:parent withIntermediateDirectories:YES attributes:nil error:nil];

    NSString *suffix = [[[[NSUUID UUID] UUIDString] substringToIndex:8] lowercaseString];
    NSString *tmpPath = [destinationPath stringByAppendingFormat:@".btpart-%@", suffix];
    FILE *fp = fopen(tmpPath.fileSystemRepresentation, "wb");
    if (!fp) {
        if (error) *error = BTBulkError(9, @"Unable to create temporary file");
        return nil;
    }

    CC_SHA256_CTX sha;
    CC_SHA256_Init(&sha);
    uint64_t totalRead = 0;
    NSString *verifiedHex = nil;
    NSError *streamErr = nil;

    while (YES) {
        uint8_t kind = 0;
        NSData *payload = nil;
        if (!BTBulkReadPacket(stream, &kind, &payload)) {
            streamErr = BTBulkError(10, @"Bulk file stream interrupted");
            break;
        }
        if (kind == kBTBulkKindData) {
            if (payload.length > 0) {
                CC_SHA256_Update(&sha, payload.bytes, (CC_LONG)payload.length);
                if (fwrite(payload.bytes, 1, payload.length, fp) != payload.length) {
                    streamErr = BTBulkError(11, @"Disk write failed");
                    break;
                }
                totalRead += payload.length;
                if (progress) progress(totalRead);
            }
        } else if (kind == kBTBulkKindEnd) {
            if (payload.length != CC_SHA256_DIGEST_LENGTH) {
                streamErr = BTBulkError(12, @"Invalid SHA-256 trailer length");
                break;
            }
            uint8_t actual[CC_SHA256_DIGEST_LENGTH];
            CC_SHA256_Final(actual, &sha);
            if (memcmp(actual, payload.bytes, CC_SHA256_DIGEST_LENGTH) != 0) {
                streamErr = BTBulkError(13, @"SHA-256 verification failed");
                break;
            }
            verifiedHex = BTBulkHex(actual, CC_SHA256_DIGEST_LENGTH);
            break;
        } else if (kind == kBTBulkKindError) {
            NSString *msg = [[NSString alloc] initWithData:payload encoding:NSUTF8StringEncoding] ?: @"Remote error";
            streamErr = BTBulkError(14, msg);
            break;
        } else {
            streamErr = BTBulkError(15, @"Unexpected bulk packet kind");
            break;
        }
    }

    fflush(fp);
    fclose(fp);

    if (!verifiedHex || streamErr) {
        unlink(tmpPath.fileSystemRepresentation);
        if (error) *error = streamErr ?: BTBulkError(16, @"Incomplete file transfer");
        return nil;
    }

    [fm removeItemAtPath:destinationPath error:nil];
    NSError *moveErr = nil;
    if (![fm moveItemAtPath:tmpPath toPath:destinationPath error:&moveErr]) {
        unlink(tmpPath.fileSystemRepresentation);
        if (error) *error = moveErr ?: BTBulkError(17, @"Failed moving verified file");
        return nil;
    }
    return verifiedHex;
}

+ (nullable NSString *)receiveDirectoryStream:(BTTlsStream *)stream
                                       toPath:(NSString *)destinationDirectory
                                       progress:(void (^)(uint64_t))progress
                                        error:(NSError **)error {
    NSFileManager *fm = [NSFileManager defaultManager];
    if (![fm createDirectoryAtPath:destinationDirectory withIntermediateDirectories:YES attributes:nil error:error]) {
        return nil;
    }

    CC_SHA256_CTX overallSha;
    CC_SHA256_Init(&overallSha);
    CC_SHA256_CTX fileSha;
    FILE *activeFp = NULL;
    NSString *activeTmpPath = nil;
    NSString *activeFinalPath = nil;
    uint64_t totalRead = 0;
    NSString *verifiedHex = nil;
    NSError *streamErr = nil;

    while (YES) {
        uint8_t kind = 0;
        NSData *payload = nil;
        if (!BTBulkReadPacket(stream, &kind, &payload)) {
            streamErr = BTBulkError(18, @"Bulk directory stream interrupted");
            break;
        }

        if (kind == kBTBulkKindDirEntry) {
            if (activeFp || payload.length < 4) {
                streamErr = BTBulkError(19, @"Malformed directory entry");
                break;
            }
            const uint8_t *p = (const uint8_t *)payload.bytes;
            uint32_t nameLen = BTBulkReadU32LE(p);
            if (payload.length != (NSUInteger)(4 + nameLen)) {
                streamErr = BTBulkError(20, @"Invalid directory entry length");
                break;
            }
            NSString *rel = [[NSString alloc] initWithBytes:p + 4 length:nameLen encoding:NSUTF8StringEncoding];
            NSString *targetDir = BTBulkResolveRelativeUnderRoot(destinationDirectory, rel);
            if (!targetDir) {
                streamErr = BTBulkError(21, @"Unsafe directory entry path rejected");
                break;
            }
            [fm createDirectoryAtPath:targetDir withIntermediateDirectories:YES attributes:nil error:nil];
            CC_SHA256_Update(&overallSha, payload.bytes, (CC_LONG)payload.length);
        } else if (kind == kBTBulkKindFileBegin) {
            if (activeFp || payload.length < 20) {
                streamErr = BTBulkError(22, @"Malformed file entry header");
                break;
            }
            const uint8_t *p = (const uint8_t *)payload.bytes;
            uint32_t nameLen = BTBulkReadU32LE(p);
            (void)BTBulkReadU64LE(p + 4);
            (void)BTBulkReadU64LE(p + 12);
            if (payload.length != (NSUInteger)(20 + nameLen)) {
                streamErr = BTBulkError(23, @"Invalid file entry header length");
                break;
            }
            NSString *rel = [[NSString alloc] initWithBytes:p + 20 length:nameLen encoding:NSUTF8StringEncoding];
            NSString *targetFile = BTBulkResolveRelativeUnderRoot(destinationDirectory, rel);
            if (!targetFile) {
                streamErr = BTBulkError(24, @"Unsafe file entry path rejected");
                break;
            }
            [fm createDirectoryAtPath:[targetFile stringByDeletingLastPathComponent] withIntermediateDirectories:YES attributes:nil error:nil];
            NSString *suffix = [[[[NSUUID UUID] UUIDString] substringToIndex:8] lowercaseString];
            activeTmpPath = [targetFile stringByAppendingFormat:@".btpart-%@", suffix];
            activeFinalPath = targetFile;
            activeFp = fopen(activeTmpPath.fileSystemRepresentation, "wb");
            if (!activeFp) {
                streamErr = BTBulkError(25, @"Unable to open directory entry temp file");
                break;
            }
            CC_SHA256_Init(&fileSha);
            CC_SHA256_Update(&overallSha, payload.bytes, (CC_LONG)payload.length);
        } else if (kind == kBTBulkKindData) {
            if (!activeFp) {
                streamErr = BTBulkError(26, @"Unexpected data outside file entry");
                break;
            }
            if (payload.length > 0) {
                CC_SHA256_Update(&fileSha, payload.bytes, (CC_LONG)payload.length);
                CC_SHA256_Update(&overallSha, payload.bytes, (CC_LONG)payload.length);
                if (fwrite(payload.bytes, 1, payload.length, activeFp) != payload.length) {
                    streamErr = BTBulkError(27, @"Disk write failed");
                    break;
                }
                totalRead += payload.length;
                if (progress) progress(totalRead);
            }
        } else if (kind == kBTBulkKindFileEnd) {
            if (!activeFp || payload.length != CC_SHA256_DIGEST_LENGTH) {
                streamErr = BTBulkError(28, @"Invalid file entry SHA-256 trailer");
                break;
            }
            uint8_t fileActual[CC_SHA256_DIGEST_LENGTH];
            CC_SHA256_Final(fileActual, &fileSha);
            if (memcmp(fileActual, payload.bytes, CC_SHA256_DIGEST_LENGTH) != 0) {
                streamErr = BTBulkError(29, @"Per-file SHA-256 mismatch inside directory stream");
                break;
            }
            CC_SHA256_Update(&overallSha, fileActual, CC_SHA256_DIGEST_LENGTH);
            fflush(activeFp);
            fclose(activeFp);
            activeFp = NULL;
            [fm removeItemAtPath:activeFinalPath error:nil];
            [fm moveItemAtPath:activeTmpPath toPath:activeFinalPath error:nil];
            activeTmpPath = nil;
            activeFinalPath = nil;
        } else if (kind == kBTBulkKindEnd) {
            if (activeFp || payload.length != CC_SHA256_DIGEST_LENGTH) {
                streamErr = BTBulkError(30, @"Invalid overall SHA-256 trailer");
                break;
            }
            uint8_t overallActual[CC_SHA256_DIGEST_LENGTH];
            CC_SHA256_Final(overallActual, &overallSha);
            if (memcmp(overallActual, payload.bytes, CC_SHA256_DIGEST_LENGTH) != 0) {
                streamErr = BTBulkError(31, @"Overall directory SHA-256 verification failed");
                break;
            }
            verifiedHex = BTBulkHex(overallActual, CC_SHA256_DIGEST_LENGTH);
            break;
        } else if (kind == kBTBulkKindError) {
            NSString *msg = [[NSString alloc] initWithData:payload encoding:NSUTF8StringEncoding] ?: @"Remote error";
            streamErr = BTBulkError(32, msg);
            break;
        } else {
            streamErr = BTBulkError(33, @"Unexpected packet kind in directory stream");
            break;
        }
    }

    if (activeFp) {
        fclose(activeFp);
        if (activeTmpPath) unlink(activeTmpPath.fileSystemRepresentation);
    }
    if (!verifiedHex || streamErr) {
        if (error) *error = streamErr ?: BTBulkError(34, @"Incomplete directory transfer");
        return nil;
    }
    return verifiedHex;
}

+ (nullable NSString *)pushFileWithWifiClient:(BTWifiClient *)wifiClient
                               candidateHosts:(NSArray<NSString *> *)hosts
                                     bulkPort:(uint16_t)bulkPort
                                  fingerprint:(NSString *)fingerprintHex
                                   sessionKey:(NSData *)sessionKey
                                     deviceId:(NSString *)deviceId
                                   deviceName:(NSString *)deviceName
                                   transferId:(NSString *)transferId
                                    itemIndex:(NSInteger)itemIndex
                                   sourcePath:(NSString *)sourcePath
                                     progress:(void (^)(uint64_t))progress
                                        error:(NSError **)error {
    FILE *fp = fopen(sourcePath.fileSystemRepresentation, "rb");
    if (!fp) {
        if (error) *error = BTBulkError(40, @"Unable to open local source file for push");
        return nil;
    }

    BTTlsStream *stream = [self openAuthenticatedBulkStreamWithWifiClient:wifiClient
                                                          candidateHosts:hosts
                                                                bulkPort:bulkPort
                                                             fingerprint:fingerprintHex
                                                              sessionKey:sessionKey
                                                                deviceId:deviceId
                                                              deviceName:deviceName
                                                                   error:error];
    if (!stream) {
        fclose(fp);
        return nil;
    }

    NSString *reqId = [[[NSUUID UUID] UUIDString] stringByReplacingOccurrencesOfString:@"-" withString:@""].lowercaseString;
    if (!BTBulkWriteWireMessage(stream, @"bulk.push", @{
        @"transferId": transferId ?: @"",
        @"itemIndex": @(itemIndex),
        @"isDirectory": @NO
    }, reqId)) {
        fclose(fp);
        [stream close];
        if (error) *error = BTBulkError(41, @"Failed sending bulk.push");
        return nil;
    }

    NSDictionary *reply = BTBulkReadWireMessage(stream);
    if (![reply[@"type"] isEqualToString:@"bulk.ready"]) {
        fclose(fp);
        [stream close];
        NSString *msg = [reply[@"body"][@"error"] isKindOfClass:NSString.class] ? reply[@"body"][@"error"] : @"Bulk push rejected";
        if (error) *error = BTBulkError(42, msg);
        return nil;
    }

    uint8_t *buf = malloc(kBTBulkChunkSize);
    if (!buf) {
        fclose(fp);
        [stream close];
        if (error) *error = BTBulkError(43, @"Out of memory");
        return nil;
    }

    CC_SHA256_CTX sha;
    CC_SHA256_Init(&sha);
    uint64_t totalSent = 0;
    BOOL ok = YES;
    size_t n = 0;

    while ((n = fread(buf, 1, kBTBulkChunkSize, fp)) > 0) {
        CC_SHA256_Update(&sha, buf, (CC_LONG)n);
        if (!BTBulkWritePacket(stream, kBTBulkKindData, buf, n)) {
            ok = NO;
            break;
        }
        totalSent += n;
        if (progress) progress(totalSent);
    }
    if (ferror(fp)) ok = NO;
    free(buf);
    fclose(fp);

    if (!ok) {
        [stream close];
        if (error) *error = BTBulkError(44, @"Failed streaming file bytes over Bulk TLS");
        return nil;
    }

    uint8_t digest[CC_SHA256_DIGEST_LENGTH];
    CC_SHA256_Final(digest, &sha);
    if (!BTBulkWritePacket(stream, kBTBulkKindEnd, digest, sizeof(digest))) {
        [stream close];
        if (error) *error = BTBulkError(45, @"Failed sending SHA-256 verification trailer");
        return nil;
    }

    [stream close];
    return BTBulkHex(digest, sizeof(digest));
}

@end
