#include "updater.h"
#include "util.h"
#include "version.h"
#include <bcrypt.h>
#include <winhttp.h>
#include <algorithm>
#include <cwctype>
#include <vector>
#include <memory>

namespace panel {

namespace {

struct SemVerParts {
    int major = 0;
    int minor = 0;
    int patch = 0;
    std::wstring prerelease;
    bool valid = false;
};

SemVerParts ParseSemVer(std::wstring text) {
    text = TrimWide(text);
    if (!text.empty() && (text[0] == L'v' || text[0] == L'V')) text.erase(0, 1);
    auto plus = text.find(L'+');
    if (plus != std::wstring::npos) text.resize(plus);
    auto dash = text.find(L'-');
    SemVerParts parts{};
    if (dash != std::wstring::npos) {
        parts.prerelease = text.substr(dash + 1);
        text.resize(dash);
    }
    int nums[3] = {0, 0, 0};
    int idx = 0;
    size_t pos = 0;
    while (pos < text.size() && idx < 3) {
        auto dot = text.find(L'.', pos);
        std::wstring seg = (dot == std::wstring::npos) ? text.substr(pos) : text.substr(pos, dot - pos);
        if (seg.empty()) return {};
        for (wchar_t c : seg) {
            if (c < L'0' || c > L'9') return {};
        }
        nums[idx++] = _wtoi(seg.c_str());
        if (dot == std::wstring::npos) break;
        pos = dot + 1;
    }
    if (idx == 0) return {};
    parts.major = nums[0];
    parts.minor = nums[1];
    parts.patch = nums[2];
    parts.valid = true;
    return parts;
}

std::wstring BytesToLowerHex(const unsigned char* bytes, size_t len) {
    static constexpr wchar_t kHex[] = L"0123456789abcdef";
    std::wstring out;
    out.reserve(len * 2);
    for (size_t i = 0; i < len; ++i) {
        out.push_back(kHex[(bytes[i] >> 4) & 0xF]);
        out.push_back(kHex[bytes[i] & 0xF]);
    }
    return out;
}

constexpr bool RetryHttpStatus(DWORD code) {
    return code == 408 || code == 500 || code == 502 || code == 503 || code == 504;
}

constexpr bool RetryNetworkError(DWORD code) {
    return code == ERROR_WINHTTP_TIMEOUT || code == ERROR_WINHTTP_CANNOT_CONNECT ||
           code == ERROR_WINHTTP_CONNECTION_ERROR || code == ERROR_WINHTTP_NAME_NOT_RESOLVED ||
           code == ERROR_WINHTTP_RESEND_REQUEST;
}

static_assert(RetryHttpStatus(503) && !RetryHttpStatus(404) && !RetryHttpStatus(407));
static_assert(RetryNetworkError(ERROR_WINHTTP_TIMEOUT) && !RetryNetworkError(ERROR_WINHTTP_SECURE_FAILURE));

bool HttpDownloadOnce(
    const std::wstring& url,
    std::string* outMemory,
    const std::wstring& destFile,
    uint64_t maxBytes,
    std::wstring& outError,
    uint64_t knownTotalBytes,
    const DownloadProgressCallback& onProgress,
    bool& retry) {

    retry = false;
    auto networkError = [&](const wchar_t* stage, DWORD code) {
        retry = RetryNetworkError(code);
        outError = std::wstring(stage) + L"（WinHTTP " + std::to_wstring(code) + L"）";
    };

    URL_COMPONENTSW uc{};
    uc.dwStructSize = sizeof(uc);
    wchar_t host[256]{};
    wchar_t path[2048]{};
    uc.lpszHostName = host;
    uc.dwHostNameLength = static_cast<DWORD>(std::size(host));
    uc.lpszUrlPath = path;
    uc.dwUrlPathLength = static_cast<DWORD>(std::size(path));
    if (!WinHttpCrackUrl(url.c_str(), static_cast<DWORD>(url.size()), 0, &uc)) {
        outError = L"更新地址无效";
        return false;
    }
    if (uc.nScheme != INTERNET_SCHEME_HTTPS) {
        outError = L"仅支持 HTTPS 安全更新源";
        return false;
    }

    HINTERNET hSession = WinHttpOpen(
        L"GravityGuardian/" PANEL_VERSION_WIDE,
        WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY,
        WINHTTP_NO_PROXY_NAME,
        WINHTTP_NO_PROXY_BYPASS,
        0);
    if (!hSession) {
        hSession = WinHttpOpen(
            L"GravityGuardian/" PANEL_VERSION_WIDE,
            WINHTTP_ACCESS_TYPE_DEFAULT_PROXY,
            WINHTTP_NO_PROXY_NAME,
            WINHTTP_NO_PROXY_BYPASS,
            0);
    }
    if (!hSession) {
        outError = L"无法初始化 WinHTTP 网络会话";
        return false;
    }

    WinHttpSetTimeouts(hSession, 10000, 15000, 15000, 60000);
    DWORD redirectPolicy = WINHTTP_OPTION_REDIRECT_POLICY_ALWAYS;
    WinHttpSetOption(hSession, WINHTTP_OPTION_REDIRECT_POLICY, &redirectPolicy, sizeof(redirectPolicy));

    HINTERNET hConnect = WinHttpConnect(hSession, host, uc.nPort, 0);
    if (!hConnect) {
        WinHttpCloseHandle(hSession);
        outError = L"无法连接更新服务器";
        return false;
    }

    const wchar_t* acceptTypes[] = {L"*/*", nullptr};
    HINTERNET hRequest = WinHttpOpenRequest(
        hConnect,
        L"GET",
        path[0] ? path : L"/",
        nullptr,
        WINHTTP_NO_REFERER,
        acceptTypes,
        WINHTTP_FLAG_SECURE);
    if (!hRequest) {
        WinHttpCloseHandle(hConnect);
        WinHttpCloseHandle(hSession);
        outError = L"创建更新请求失败";
        return false;
    }

    WinHttpSetOption(hRequest, WINHTTP_OPTION_REDIRECT_POLICY, &redirectPolicy, sizeof(redirectPolicy));

    bool ok = false;
    HANDLE hFile = INVALID_HANDLE_VALUE;
    do {
        if (!WinHttpSendRequest(hRequest, WINHTTP_NO_ADDITIONAL_HEADERS, 0, WINHTTP_NO_REQUEST_DATA, 0, 0, 0)) {
            networkError(L"发送更新请求失败", GetLastError());
            break;
        }
        if (!WinHttpReceiveResponse(hRequest, nullptr)) {
            networkError(L"接收更新响应失败", GetLastError());
            break;
        }

        DWORD statusCode = 0;
        DWORD statusLen = sizeof(statusCode);
        if (!WinHttpQueryHeaders(hRequest, WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
                                 WINHTTP_HEADER_NAME_BY_INDEX, &statusCode, &statusLen, WINHTTP_NO_HEADER_INDEX)) {
            networkError(L"读取更新响应状态失败", GetLastError());
            break;
        }
        if (statusCode < 200 || statusCode >= 300) {
            retry = RetryHttpStatus(statusCode);
            outError = L"更新服务器返回 HTTP 状态 " + std::to_wstring(statusCode);
            break;
        }

        uint64_t totalBytes = knownTotalBytes;
        wchar_t contentLengthBuf[64]{};
        DWORD contentLengthBytes = sizeof(contentLengthBuf);
        if (WinHttpQueryHeaders(hRequest, WINHTTP_QUERY_CONTENT_LENGTH,
                                WINHTTP_HEADER_NAME_BY_INDEX, contentLengthBuf, &contentLengthBytes, WINHTTP_NO_HEADER_INDEX)) {
            uint64_t headerLen = std::wcstoull(contentLengthBuf, nullptr, 10);
            if (headerLen > 0) totalBytes = headerLen;
        }

        if (!destFile.empty()) {
            std::wstring dir = GetDirectoryName(destFile);
            if (!dir.empty()) EnsureDirectoryTree(dir);
            hFile = CreateFileW(destFile.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
            if (hFile == INVALID_HANDLE_VALUE) {
                outError = L"无法创建本地临时下载文件";
                break;
            }
        } else if (outMemory) {
            outMemory->clear();
        }

        uint64_t totalRead = 0;
        uint64_t lastReportedBytes = 0;
        ULONGLONG lastReportTick = GetTickCount64();
        if (onProgress) onProgress(0, totalBytes);

        std::vector<char> buf(65536);
        bool streamErr = false;
        for (;;) {
            DWORD avail = 0;
            if (!WinHttpQueryDataAvailable(hRequest, &avail)) {
                networkError(L"读取更新数据失败", GetLastError());
                streamErr = true;
                break;
            }
            if (avail == 0) break;
            while (avail > 0) {
                DWORD toRead = static_cast<DWORD>(std::min<DWORD>(avail, static_cast<DWORD>(buf.size())));
                DWORD got = 0;
                if (!WinHttpReadData(hRequest, buf.data(), toRead, &got)) {
                    networkError(L"下载更新数据中断", GetLastError());
                    streamErr = true;
                    break;
                }
                if (got == 0) {
                    outError = L"更新数据提前结束";
                    retry = streamErr = true;
                    break;
                }
                totalRead += got;
                if (totalRead > maxBytes) {
                    outError = L"更新文件超出大小限制";
                    streamErr = true;
                    break;
                }
                if (hFile != INVALID_HANDLE_VALUE) {
                    DWORD written = 0;
                    if (!WriteFile(hFile, buf.data(), got, &written, nullptr) || written != got) {
                        outError = L"写入本地更新包失败";
                        streamErr = true;
                        break;
                    }
                } else if (outMemory) {
                    outMemory->append(buf.data(), got);
                }
                if (onProgress) {
                    const ULONGLONG now = GetTickCount64();
                    if (totalRead - lastReportedBytes >= 262144ULL || now - lastReportTick >= 100ULL) {
                        lastReportedBytes = totalRead;
                        lastReportTick = now;
                        onProgress(totalRead, totalBytes);
                    }
                }
                avail -= got;
            }
            if (streamErr) break;
        }
        if (!streamErr && totalBytes && totalRead < totalBytes) {
            outError = L"更新数据不完整，收到 " + std::to_wstring(totalRead) + L" / " + std::to_wstring(totalBytes) + L" 字节";
            retry = streamErr = true;
        }
        if (!streamErr) {
            if (hFile != INVALID_HANDLE_VALUE) FlushFileBuffers(hFile);
            if (onProgress) onProgress(totalRead, totalBytes > 0 ? totalBytes : totalRead);
            ok = true;
        }
    } while (false);

    if (hFile != INVALID_HANDLE_VALUE) {
        CloseHandle(hFile);
        if (!ok && !destFile.empty()) DeleteFileW(destFile.c_str());
    }
    WinHttpCloseHandle(hRequest);
    WinHttpCloseHandle(hConnect);
    WinHttpCloseHandle(hSession);
    return ok;
}

bool HttpDownloadToFileOrMemory(
    const std::wstring& url, std::string* outMemory, const std::wstring& destFile,
    uint64_t maxBytes, std::wstring& outError, uint64_t knownTotalBytes = 0,
    const DownloadProgressCallback& onProgress = {}) {
    for (unsigned attempt = 1; ; ++attempt) {
        bool retry = false;
        outError.clear();
        if (HttpDownloadOnce(url, outMemory, destFile, maxBytes, outError, knownTotalBytes, onProgress, retry))
            return true;
        if (!retry || attempt >= 3) {
            if (attempt > 1) outError += L"（已尝试 " + std::to_wstring(attempt) + L" 次）";
            return false;
        }
        Sleep(1000 * attempt);
    }
}

} // namespace

int CompareSemVer(const std::wstring& a, const std::wstring& b) {
    SemVerParts pa = ParseSemVer(a);
    SemVerParts pb = ParseSemVer(b);
    if (!pa.valid || !pb.valid) {
        return _wcsicmp(a.c_str(), b.c_str());
    }
    if (pa.major != pb.major) return pa.major < pb.major ? -1 : 1;
    if (pa.minor != pb.minor) return pa.minor < pb.minor ? -1 : 1;
    if (pa.patch != pb.patch) return pa.patch < pb.patch ? -1 : 1;
    if (pa.prerelease.empty() != pb.prerelease.empty()) {
        return pa.prerelease.empty() ? 1 : -1;
    }
    return _wcsicmp(pa.prerelease.c_str(), pb.prerelease.c_str());
}

bool IsValidSha256Hex(const std::wstring& hex) {
    if (hex.size() != 64) return false;
    for (wchar_t c : hex) {
        if (!((c >= L'0' && c <= L'9') || (c >= L'a' && c <= L'f') || (c >= L'A' && c <= L'F')))
            return false;
    }
    return true;
}

bool IsSafeFileName(const std::wstring& name) {
    if (name.empty() || name == L"." || name == L"..") return false;
    for (wchar_t c : name) {
        if (c == L'\\' || c == L'/' || c == L':' || c < 32) return false;
    }
    return true;
}

bool ComputeBufferSha256Hex(const void* data, size_t length, std::wstring& outHex) {
    outHex.clear();
    BCRYPT_ALG_HANDLE hAlg = nullptr;
    BCRYPT_HASH_HANDLE hHash = nullptr;
    if (BCryptOpenAlgorithmProvider(&hAlg, BCRYPT_SHA256_ALGORITHM, nullptr, 0) != 0) return false;

    bool ok = false;
    do {
        DWORD objLen = 0, cbData = 0, hashLen = 0;
        if (BCryptGetProperty(hAlg, BCRYPT_OBJECT_LENGTH, reinterpret_cast<PUCHAR>(&objLen), sizeof(objLen), &cbData, 0) != 0 ||
            BCryptGetProperty(hAlg, BCRYPT_HASH_LENGTH, reinterpret_cast<PUCHAR>(&hashLen), sizeof(hashLen), &cbData, 0) != 0 ||
            hashLen != 32) {
            break;
        }
        std::vector<UCHAR> hashObj(objLen);
        std::vector<UCHAR> digest(hashLen);
        if (BCryptCreateHash(hAlg, &hHash, hashObj.data(), objLen, nullptr, 0, 0) != 0) break;
        if (length > 0 && BCryptHashData(hHash, reinterpret_cast<PUCHAR>(const_cast<void*>(data)), static_cast<ULONG>(length), 0) != 0) break;
        if (BCryptFinishHash(hHash, digest.data(), hashLen, 0) != 0) break;
        outHex = BytesToLowerHex(digest.data(), digest.size());
        ok = true;
    } while (false);

    if (hHash) BCryptDestroyHash(hHash);
    BCryptCloseAlgorithmProvider(hAlg, 0);
    return ok;
}

bool ComputeFileSha256Hex(const std::wstring& filePath, std::wstring& outHex, std::wstring& outError) {
    outHex.clear();
    HANDLE hFile = CreateFileW(filePath.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_FLAG_SEQUENTIAL_SCAN, nullptr);
    if (hFile == INVALID_HANDLE_VALUE) {
        outError = L"无法打开待校验文件";
        return false;
    }

    BCRYPT_ALG_HANDLE hAlg = nullptr;
    BCRYPT_HASH_HANDLE hHash = nullptr;
    if (BCryptOpenAlgorithmProvider(&hAlg, BCRYPT_SHA256_ALGORITHM, nullptr, 0) != 0) {
        CloseHandle(hFile);
        outError = L"无法初始化 SHA256 算法";
        return false;
    }

    bool ok = false;
    do {
        DWORD objLen = 0, cbData = 0, hashLen = 0;
        if (BCryptGetProperty(hAlg, BCRYPT_OBJECT_LENGTH, reinterpret_cast<PUCHAR>(&objLen), sizeof(objLen), &cbData, 0) != 0 ||
            BCryptGetProperty(hAlg, BCRYPT_HASH_LENGTH, reinterpret_cast<PUCHAR>(&hashLen), sizeof(hashLen), &cbData, 0) != 0 ||
            hashLen != 32) {
            outError = L"SHA256 属性读取失败";
            break;
        }
        std::vector<UCHAR> hashObj(objLen);
        std::vector<UCHAR> digest(hashLen);
        if (BCryptCreateHash(hAlg, &hHash, hashObj.data(), objLen, nullptr, 0, 0) != 0) {
            outError = L"无法创建 SHA256 哈希器";
            break;
        }
        std::vector<UCHAR> buf(65536);
        bool readErr = false;
        for (;;) {
            DWORD got = 0;
            if (!ReadFile(hFile, buf.data(), static_cast<DWORD>(buf.size()), &got, nullptr)) {
                readErr = true;
                break;
            }
            if (got == 0) break;
            if (BCryptHashData(hHash, buf.data(), got, 0) != 0) {
                readErr = true;
                break;
            }
        }
        if (readErr || BCryptFinishHash(hHash, digest.data(), hashLen, 0) != 0) {
            outError = L"计算文件 SHA256 失败";
            break;
        }
        outHex = BytesToLowerHex(digest.data(), digest.size());
        ok = true;
    } while (false);

    if (hHash) BCryptDestroyHash(hHash);
    BCryptCloseAlgorithmProvider(hAlg, 0);
    CloseHandle(hFile);
    return ok;
}

UpdateConfig LoadUpdateConfig(const std::wstring& path) {
    UpdateConfig cfg{};
    std::string raw;
    if (!ReadFileUtf8(path, raw)) return cfg;
    JsonValue doc;
    if (!JsonValue::Parse(raw, doc) || doc.kind != JsonValue::Kind::Object) return cfg;
    if (auto v = doc.GetWide("provider"); !v.empty()) cfg.provider = v;
    if (auto v = doc.GetWide("repository"); !v.empty()) cfg.repository = v;
    if (auto v = doc.GetWide("channel"); !v.empty()) cfg.channel = v;
    if (auto v = doc.GetWide("manifestAsset"); !v.empty()) cfg.manifestAsset = v;
    cfg.localFeedDirectory = doc.GetWide("localFeedDirectory");
    return cfg;
}

UpdateCheckResult CheckForUpdate(const UpdateConfig& config, const std::wstring& currentVersion, const std::wstring& distribution) {
    UpdateCheckResult res{};
    std::string manifestRaw;
    if (!config.localFeedDirectory.empty()) {
        std::wstring manifestName = IsSafeFileName(config.manifestAsset) ? config.manifestAsset : L"release-manifest.json";
        std::wstring localPath = JoinPath(config.localFeedDirectory, manifestName);
        if (!ReadFileUtf8(localPath, manifestRaw)) {
            res.error = L"无法读取本地更新清单: " + localPath;
            return res;
        }
    } else {
        if (config.repository.empty() || config.repository.find(L'/') == std::wstring::npos) {
            res.error = L"尚未配置有效的 GitHub 仓库（owner/repo）";
            return res;
        }
        std::wstring manifestName = IsSafeFileName(config.manifestAsset) ? config.manifestAsset : L"release-manifest.json";
        std::wstring url = L"https://github.com/" + config.repository + L"/releases/latest/download/" + manifestName;
        if (!HttpDownloadToFileOrMemory(url, &manifestRaw, L"", 1024 * 1024, res.error)) {
            return res;
        }
    }

    JsonValue doc;
    std::string parseErr;
    if (!JsonValue::Parse(manifestRaw, doc, &parseErr) || doc.kind != JsonValue::Kind::Object) {
        res.error = L"更新清单 JSON 格式无效";
        return res;
    }

    res.manifest.version = TrimWide(doc.GetWide("version"));
    res.manifest.publishedAt = doc.GetWide("publishedAt");
    res.manifest.assetName = TrimWide(doc.GetWide("assetName"));
    res.manifest.downloadUrl = TrimWide(doc.GetWide("downloadUrl"));
    res.manifest.sha256 = TrimWide(doc.GetWide("sha256"));
    res.manifest.sizeBytes = static_cast<uint64_t>(std::max<int64_t>(0, doc.GetInt64("sizeBytes", 0)));
    res.manifest.minAntigravityVersion = doc.GetWide("minAntigravityVersion");
    res.manifest.releaseNotes = doc.GetWide("releaseNotes");

    if (distribution == L"lite" || distribution == L"portable") {
        const auto* choices = doc.Get("distributions");
        const auto* asset = choices ? choices->Get(distribution == L"portable" ? "portable" : "lite") : nullptr;
        if (!asset || asset->kind != JsonValue::Kind::Object) {
            res.error = L"此版本的更新源未提供当前类型的安装包";
            return res;
        }
        res.manifest.assetName = TrimWide(asset->GetWide("assetName"));
        res.manifest.downloadUrl = TrimWide(asset->GetWide("downloadUrl"));
        res.manifest.sha256 = TrimWide(asset->GetWide("sha256"));
        res.manifest.sizeBytes = static_cast<uint64_t>(std::max<int64_t>(0, asset->GetInt64("sizeBytes", 0)));
        if (res.manifest.sizeBytes == 0) {
            res.error = L"Lite 更新清单未提供有效的安装包大小";
            return res;
        }
    }
    if (res.manifest.version.empty() || !IsSafeFileName(res.manifest.assetName) || !IsValidSha256Hex(res.manifest.sha256)) {
        res.error = L"更新清单缺少必要字段（version / assetName / sha256）";
        return res;
    }

    res.ok = true;
    res.hasUpdate = CompareSemVer(res.manifest.version, currentVersion) > 0;
    return res;
}

bool DownloadAndVerifyUpdate(
    const UpdateConfig& config,
    const UpdateManifest& manifest,
    const std::wstring& stagingDir,
    std::wstring& outZipPath,
    std::wstring& outError,
    DownloadProgressCallback onProgress) {

    outZipPath.clear();
    if (!IsSafeFileName(manifest.assetName) || !IsValidSha256Hex(manifest.sha256)) {
        outError = L"更新包清单元数据不合法";
        return false;
    }
    if (!EnsureDirectoryTree(stagingDir)) {
        outError = L"无法创建更新暂存目录";
        return false;
    }

    std::wstring finalZip = JoinPath(stagingDir, manifest.assetName);
    std::wstring partZip = finalZip + L".part";
    DeleteFileW(partZip.c_str());

    if (!config.localFeedDirectory.empty()) {
        std::wstring srcZip = JoinPath(config.localFeedDirectory, manifest.assetName);
        if (onProgress) onProgress(0, manifest.sizeBytes);
        if (!CopyFileW(srcZip.c_str(), partZip.c_str(), FALSE)) {
            outError = L"复制本地更新包失败: " + srcZip;
            return false;
        }
        if (onProgress) onProgress(manifest.sizeBytes, manifest.sizeBytes);
    } else {
        std::wstring url = manifest.downloadUrl;
        if (url.empty()) {
            url = L"https://github.com/" + config.repository + L"/releases/latest/download/" + manifest.assetName;
        }
        if (!HttpDownloadToFileOrMemory(url, nullptr, partZip, 512ULL * 1024ULL * 1024ULL, outError, manifest.sizeBytes, onProgress)) {
            return false;
        }
    }

    WIN32_FILE_ATTRIBUTE_DATA info{};
    uint64_t actualSize = 0;
    if (!GetFileAttributesExW(partZip.c_str(), GetFileExInfoStandard, &info)) {
        DeleteFileW(partZip.c_str());
        outError = L"无法读取已下载的更新包信息";
        return false;
    }
    actualSize = (static_cast<uint64_t>(info.nFileSizeHigh) << 32) | info.nFileSizeLow;
    if (manifest.sizeBytes && actualSize != manifest.sizeBytes) {
        DeleteFileW(partZip.c_str());
        outError = L"更新包大小与清单不一致";
        return false;
    }
    if (onProgress) onProgress(actualSize, actualSize);
    std::wstring actualSha;
    if (!ComputeFileSha256Hex(partZip, actualSha, outError)) {
        DeleteFileW(partZip.c_str());
        return false;
    }
    if (_wcsicmp(actualSha.c_str(), manifest.sha256.c_str()) != 0) {
        DeleteFileW(partZip.c_str());
        outError = L"更新包 SHA-256 校验不匹配，已拒绝安装";
        return false;
    }

    if (!MoveFileExW(partZip.c_str(), finalZip.c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH)) {
        DeleteFileW(partZip.c_str());
        outError = L"无法提交已校验的更新包";
        return false;
    }

    outZipPath = finalZip;
    return true;
}

namespace {

std::wstring GetCurrentUtcIsoTimestamp() {
    SYSTEMTIME st{};
    GetSystemTime(&st);
    wchar_t buf[32]{};
    std::swprintf(buf, std::size(buf), L"%04u-%02u-%02uT%02u:%02u:%02uZ",
                  static_cast<unsigned>(st.wYear),
                  static_cast<unsigned>(st.wMonth),
                  static_cast<unsigned>(st.wDay),
                  static_cast<unsigned>(st.wHour),
                  static_cast<unsigned>(st.wMinute),
                  static_cast<unsigned>(st.wSecond));
    return buf;
}

bool SameNormalizedPath(const std::wstring& left, const std::wstring& right) {
    if (left.empty() || right.empty()) return false;
    wchar_t a[MAX_PATH * 2]{}, b[MAX_PATH * 2]{};
    DWORD la = GetFullPathNameW(left.c_str(), static_cast<DWORD>(std::size(a)), a, nullptr);
    DWORD lb = GetFullPathNameW(right.c_str(), static_cast<DWORD>(std::size(b)), b, nullptr);
    if (la == 0 || la >= std::size(a) || lb == 0 || lb >= std::size(b)) {
        return _wcsicmp(left.c_str(), right.c_str()) == 0;
    }
    return _wcsicmp(a, b) == 0;
}

bool CopyFileIfDifferent(const std::wstring& src, const std::wstring& dst) {
    if (SameNormalizedPath(src, dst)) return FileExists(dst);
    return CopyFileW(src.c_str(), dst.c_str(), FALSE) != FALSE;
}

void SetJsonString(JsonValue& obj, const char* key, const std::wstring& val) {
    JsonValue j;
    j.kind = JsonValue::Kind::String;
    j.strVal = WideToUtf8(val);
    obj.objVal.insert_or_assign(key, std::move(j));
}

void SetJsonInt(JsonValue& obj, const char* key, int64_t val) {
    JsonValue j;
    j.kind = JsonValue::Kind::Int;
    j.intVal = val;
    j.doubleVal = static_cast<double>(val);
    obj.objVal.insert_or_assign(key, std::move(j));
}

void SetJsonBool(JsonValue& obj, const char* key, bool val) {
    JsonValue j;
    j.kind = JsonValue::Kind::Bool;
    j.boolVal = val;
    obj.objVal.insert_or_assign(key, std::move(j));
}

} // namespace

void RecordUpdateFailure(const std::wstring& dataDir, const wchar_t* stage, const std::wstring& error) {
    if (dataDir.empty()) return;
    const auto dir = JoinPath(dataDir, L"updates");
    if (!EnsureDirectoryTree(dir)) return;
    const auto line = GetCurrentUtcIsoTimestamp() + L" v" PANEL_VERSION_WIDE L" [" + stage + L"] " + error + L"\r\n";
    WriteFileUtf8Atomic(JoinPath(dir, L"last-update-failure.log"), WideToUtf8(line));
}

bool ReadUpdateStatus(const std::wstring& statusPath, UpdateStatusInfo& out) {
    out = UpdateStatusInfo{};
    std::string raw;
    if (!ReadFileUtf8(statusPath, raw)) return false;
    JsonValue doc;
    if (!JsonValue::Parse(raw, doc) || doc.kind != JsonValue::Kind::Object) return false;
    out.state = doc.GetWide("state");
    out.fromVersion = doc.GetWide("fromVersion");
    out.targetVersion = doc.GetWide("targetVersion");
    out.stepIndex = static_cast<int>(doc.GetInt64("stepIndex", 0));
    out.totalSteps = static_cast<int>(doc.GetInt64("totalSteps", 7));
    out.percent = static_cast<int>(doc.GetInt64("percent", 0));
    out.message = doc.GetWide("message");
    out.detail = doc.GetWide("detail");
    out.rolledBack = doc.GetBool("rolledBack", false);
    out.workerPid = static_cast<DWORD>(std::max<int64_t>(0, doc.GetInt64("workerPid", 0)));
    out.panelExePath = doc.GetWide("panelExePath");
    out.pluginDir = doc.GetWide("pluginDir");
    out.dataDir = doc.GetWide("dataDir");
    out.geminiRoot = doc.GetWide("geminiRoot");
    out.zipPath = doc.GetWide("zipPath");
    out.expectedSha256 = doc.GetWide("expectedSha256");
    out.applyScriptPath = doc.GetWide("applyScriptPath");
    out.logPath = doc.GetWide("logPath");
    out.acknowledged = doc.GetBool("acknowledged", false);
    out.updatedAt = doc.GetWide("updatedAt");
    return !out.state.empty();
}

bool WriteUpdateStatus(const std::wstring& statusPath, const UpdateStatusInfo& info) {
    JsonValue doc;
    doc.kind = JsonValue::Kind::Object;
    SetJsonString(doc, "state", info.state);
    SetJsonString(doc, "fromVersion", info.fromVersion);
    SetJsonString(doc, "targetVersion", info.targetVersion);
    SetJsonInt(doc, "stepIndex", info.stepIndex);
    SetJsonInt(doc, "totalSteps", info.totalSteps);
    SetJsonInt(doc, "percent", info.percent);
    SetJsonString(doc, "message", info.message);
    SetJsonString(doc, "detail", info.detail);
    SetJsonBool(doc, "rolledBack", info.rolledBack);
    SetJsonInt(doc, "workerPid", static_cast<int64_t>(info.workerPid));
    SetJsonString(doc, "panelExePath", info.panelExePath);
    SetJsonString(doc, "pluginDir", info.pluginDir);
    SetJsonString(doc, "dataDir", info.dataDir);
    SetJsonString(doc, "geminiRoot", info.geminiRoot);
    SetJsonString(doc, "zipPath", info.zipPath);
    SetJsonString(doc, "expectedSha256", info.expectedSha256);
    SetJsonString(doc, "applyScriptPath", info.applyScriptPath);
    SetJsonString(doc, "logPath", info.logPath);
    SetJsonBool(doc, "acknowledged", info.acknowledged);
    SetJsonString(doc, "updatedAt", info.updatedAt.empty() ? GetCurrentUtcIsoTimestamp() : info.updatedAt);
    return WriteFileUtf8Atomic(statusPath, doc.Dump(true));
}

bool SavePendingUpdate(const std::wstring& updatesDir, const UpdateManifest& manifest, const std::wstring& zipPath) {
    if (updatesDir.empty() || zipPath.empty() || manifest.version.empty() || !IsValidSha256Hex(manifest.sha256)) {
        return false;
    }
    EnsureDirectoryTree(updatesDir);
    JsonValue doc;
    doc.kind = JsonValue::Kind::Object;
    SetJsonString(doc, "version", manifest.version);
    SetJsonString(doc, "assetName", manifest.assetName);
    SetJsonString(doc, "sha256", manifest.sha256);
    SetJsonInt(doc, "sizeBytes", static_cast<int64_t>(manifest.sizeBytes));
    SetJsonString(doc, "zipPath", zipPath);
    SetJsonString(doc, "savedAt", GetCurrentUtcIsoTimestamp());
    return WriteFileUtf8Atomic(JoinPath(updatesDir, L"pending-update.json"), doc.Dump(true));
}

bool LoadVerifiedPendingUpdate(
    const std::wstring& updatesDir,
    const std::wstring& expectedVersion,
    const std::wstring& expectedSha256,
    std::wstring& outZipPath) {
    outZipPath.clear();
    if (updatesDir.empty() || expectedVersion.empty() || !IsValidSha256Hex(expectedSha256)) return false;
    std::string raw;
    JsonValue doc;
    std::wstring pendingPath = JoinPath(updatesDir, L"pending-update.json");
    if (!ReadFileUtf8(pendingPath, raw) || !JsonValue::Parse(raw, doc) || doc.kind != JsonValue::Kind::Object) {
        return false;
    }
    if (doc.GetWide("version") != expectedVersion) return false;
    if (_wcsicmp(doc.GetWide("sha256").c_str(), expectedSha256.c_str()) != 0) return false;
    std::wstring zipPath = doc.GetWide("zipPath");
    if (zipPath.empty() || !FileExists(zipPath)) return false;
    std::wstring actualSha;
    std::wstring err;
    if (!ComputeFileSha256Hex(zipPath, actualSha, err)) return false;
    if (_wcsicmp(actualSha.c_str(), expectedSha256.c_str()) != 0) return false;
    outZipPath = zipPath;
    return true;
}

bool LaunchApplyUpdate(
    const std::wstring& zipPath,
    const std::wstring& expectedSha256,
    const std::wstring& applyScriptSource,
    const std::wstring& pluginDir,
    const std::wstring& dataDir,
    bool relaunchPanel,
    std::wstring& outError,
    const std::wstring& fromVersion,
    const std::wstring& targetVersion,
    const std::wstring& geminiRoot,
    bool launchProgressUi) {

    if (!FileExists(applyScriptSource)) {
        outError = L"缺少更新脚本 Apply-Update.ps1";
        return false;
    }
    std::wstring updatesDir = JoinPath(dataDir, L"updates");
    EnsureDirectoryTree(updatesDir);
    std::wstring stagedScript = JoinPath(updatesDir, L"apply-update.ps1");
    using Handle = std::unique_ptr<void, decltype(&CloseHandle)>;
    HANDLE lock = CreateFileW(JoinPath(updatesDir, L"launch.lock").c_str(), GENERIC_WRITE,
                              0, nullptr, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (lock == INVALID_HANDLE_VALUE) {
        outError = L"更新正在启动，或无法写入更新目录";
        return false;
    }
    Handle launchLock(lock, CloseHandle);
    const auto worker = JoinPath(updatesDir, L"GuardianUpdater.exe");
    if (!CopyFileIfDifferent(JoinPath(GetDirectoryName(applyScriptSource), L"GuardianUpdater.exe"), worker)) {
        outError = L"无法准备独立更新器，请确认没有其他更新正在运行";
        return false;
    }
    const auto helperName = L"Review-Mode.ps1";
    const auto helperSource = JoinPath(GetDirectoryName(applyScriptSource), helperName);
    if (!CopyFileIfDifferent(helperSource, JoinPath(updatesDir, helperName))) {
        outError = L"无法复制更新所需的 PowerShell 脚本";
        return false;
    }
    if (!CopyFileIfDifferent(applyScriptSource, stagedScript)) {
        outError = L"无法复制更新事务脚本";
        return false;
    }
    {
        const auto helper = L"Portable.ps1";
        if (!CopyFileIfDifferent(JoinPath(GetDirectoryName(applyScriptSource), helper), JoinPath(updatesDir, helper))) {
            outError = L"无法复制免安装版更新脚本";
            return false;
        }
    }

    std::wstring currentExe = GetExecutablePath();
    std::wstring updaterUiExe = JoinPath(updatesDir, L"updater-ui.exe");
    bool runningInUpdaterUi = SameNormalizedPath(currentExe, updaterUiExe);
    if (!runningInUpdaterUi && !currentExe.empty() && FileExists(currentExe)) {
        CopyFileW(currentExe.c_str(), updaterUiExe.c_str(), FALSE);
    }

    std::wstring statusPath = JoinPath(updatesDir, L"update-status.json");
    std::wstring logPath = JoinPath(updatesDir, L"last-update.log");
    UpdateStatusInfo prevStatus;
    bool hadPrevStatus = ReadUpdateStatus(statusPath, prevStatus);

    UpdateStatusInfo status;
    status.state = L"starting";
    status.fromVersion = !fromVersion.empty() ? fromVersion : (hadPrevStatus ? prevStatus.fromVersion : std::wstring(PANEL_VERSION_WIDE));
    status.targetVersion = !targetVersion.empty() ? targetVersion : (hadPrevStatus ? prevStatus.targetVersion : L"");
    status.stepIndex = 0;
    status.totalSteps = 7;
    status.percent = 5;
    status.message = L"正在启动更新程序…";
    status.rolledBack = false;
    status.workerPid = 0;
    if (!runningInUpdaterUi) {
        status.panelExePath = currentExe;
    } else if (hadPrevStatus && !prevStatus.panelExePath.empty()) {
        status.panelExePath = prevStatus.panelExePath;
    } else {
        std::wstring portableCandidate = JoinPath(GetDirectoryName(pluginDir), L"GravityGuardian.exe");
        status.panelExePath = FileExists(portableCandidate) ? portableCandidate : JoinPath(pluginDir, L"app\\GravityGuardian.exe");
    }
    status.pluginDir = pluginDir;
    status.dataDir = dataDir;
    status.geminiRoot = !geminiRoot.empty() ? geminiRoot : (hadPrevStatus ? prevStatus.geminiRoot : L"");
    status.zipPath = zipPath;
    status.expectedSha256 = expectedSha256;
    status.applyScriptPath = stagedScript;
    status.logPath = logPath;
    status.acknowledged = false;
    if (!WriteUpdateStatus(statusPath, status)) {
        outError = L"无法保存更新状态";
        return false;
    }

    DWORD pid = GetCurrentProcessId();
    const auto token = L"Local\\GuardianUpdate-" + std::to_wstring(pid) + L"-" + std::to_wstring(GetTickCount64());
    Handle ready(CreateEventW(nullptr, TRUE, FALSE, token.c_str()), CloseHandle);
    Handle proceed(CreateEventW(nullptr, TRUE, FALSE, (token + L"-go").c_str()), CloseHandle);
    std::wstring args = L"-StartupEvent " + token +
                        L" -WaitPid " + (runningInUpdaterUi ? std::wstring(L"0") : std::to_wstring(pid)) +
                        L" -PackageZip \"" + zipPath + L"\"" +
                        L" -ExpectedSha256 \"" + expectedSha256 + L"\"" +
                        L" -PluginDirectory \"" + pluginDir + L"\"" +
                        L" -DataDirectory \"" + dataDir + L"\"" +
                        L" -StatusFile \"" + statusPath + L"\"";
    if (!status.fromVersion.empty()) args += L" -FromVersion \"" + status.fromVersion + L"\"";
    if (!status.targetVersion.empty()) args += L" -TargetVersion \"" + status.targetVersion + L"\"";
    if (relaunchPanel) args += L" -RelaunchPanel";

    DWORD workerPid = 0;
    bool confirmed = false;
    if (ready && proceed && LaunchDetachedWithPid(worker, args, updatesDir, true, &workerPid)) {
        Handle process(OpenProcess(SYNCHRONIZE, FALSE, workerPid), CloseHandle);
        HANDLE signals[] = {ready.get(), process.get()};
        confirmed = WaitForMultipleObjects(process ? 2 : 1, signals, FALSE, 15000) == WAIT_OBJECT_0 &&
                    SetEvent(proceed.get());
    }
    if (!confirmed) {
        outError = L"更新器未确认就绪，面板将保持打开。请查看更新日志。";
        status.state = L"failed";
        status.message = outError;
        WriteUpdateStatus(statusPath, status);
        return false;
    }

    if (launchProgressUi && !runningInUpdaterUi && FileExists(updaterUiExe)) {
        std::wstring uiArgs = L"--update-progress \"" + statusPath + L"\"";
        LaunchDetached(updaterUiExe, uiArgs, updatesDir, false);
    }
    return true;
}

} // namespace panel
