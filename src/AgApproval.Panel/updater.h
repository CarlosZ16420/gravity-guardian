#pragma once

#include <windows.h>
#include <cstdint>
#include <functional>
#include <string>

namespace panel {

void RecordUpdateFailure(const std::wstring& dataDir, const wchar_t* stage, const std::wstring& error);

using DownloadProgressCallback = std::function<void(uint64_t downloadedBytes, uint64_t totalBytes)>;

struct UpdateConfig {
    std::wstring provider = L"github-releases";
    std::wstring repository = L"CarlosZ16420/gravity-guardian";
    std::wstring channel = L"stable";
    std::wstring manifestAsset = L"release-manifest.json";
    std::wstring localFeedDirectory;
};

struct UpdateManifest {
    std::wstring version;
    std::wstring publishedAt;
    std::wstring assetName;
    std::wstring downloadUrl;
    std::wstring sha256;
    uint64_t sizeBytes = 0;
    std::wstring minAntigravityVersion;
    std::wstring releaseNotes;
};

struct UpdateCheckResult {
    bool ok = false;
    bool hasUpdate = false;
    UpdateManifest manifest;
    std::wstring error;
};

struct UpdateStatusInfo {
    std::wstring state;
    std::wstring fromVersion;
    std::wstring targetVersion;
    int stepIndex = 0;
    int totalSteps = 7;
    int percent = 0;
    std::wstring message;
    std::wstring detail;
    bool rolledBack = false;
    DWORD workerPid = 0;
    std::wstring panelExePath;
    std::wstring pluginDir;
    std::wstring dataDir;
    std::wstring geminiRoot;
    std::wstring zipPath;
    std::wstring expectedSha256;
    std::wstring applyScriptPath;
    std::wstring logPath;
    bool acknowledged = false;
    std::wstring updatedAt;
};

int CompareSemVer(const std::wstring& a, const std::wstring& b);
bool IsValidSha256Hex(const std::wstring& hex);
bool IsSafeFileName(const std::wstring& name);

bool ComputeBufferSha256Hex(const void* data, size_t length, std::wstring& outHex);
bool ComputeFileSha256Hex(const std::wstring& filePath, std::wstring& outHex, std::wstring& outError);

UpdateConfig LoadUpdateConfig(const std::wstring& path);

UpdateCheckResult CheckForUpdate(const UpdateConfig& config, const std::wstring& currentVersion,
                                 const std::wstring& distribution = L"standalone");

bool DownloadAndVerifyUpdate(
    const UpdateConfig& config,
    const UpdateManifest& manifest,
    const std::wstring& stagingDir,
    std::wstring& outZipPath,
    std::wstring& outError,
    DownloadProgressCallback onProgress = nullptr);

bool ReadUpdateStatus(const std::wstring& statusPath, UpdateStatusInfo& out);
bool WriteUpdateStatus(const std::wstring& statusPath, const UpdateStatusInfo& info);
bool SavePendingUpdate(const std::wstring& updatesDir, const UpdateManifest& manifest, const std::wstring& zipPath);
bool LoadVerifiedPendingUpdate(
    const std::wstring& updatesDir,
    const std::wstring& expectedVersion,
    const std::wstring& expectedSha256,
    std::wstring& outZipPath);

bool LaunchApplyUpdate(
    const std::wstring& zipPath,
    const std::wstring& expectedSha256,
    const std::wstring& applyScriptSource,
    const std::wstring& pluginDir,
    const std::wstring& dataDir,
    bool relaunchPanel,
    std::wstring& outError,
    const std::wstring& fromVersion = L"",
    const std::wstring& targetVersion = L"",
    const std::wstring& geminiRoot = L"",
    bool launchProgressUi = true);

} // namespace panel
