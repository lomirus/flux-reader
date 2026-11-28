#include <windows.h>
#include <appmodel.h>
#include <commctrl.h>
#include <msi.h>
#include <strsafe.h>
#include <vector>

#include <BootstrapperApplicationTypes.h>
#include <BAFunctions.h>

namespace
{
#if defined(_M_ARM64)
    constexpr UINT32 targetArchitecture = PROCESSOR_ARCHITECTURE_ARM64;
#elif defined(_M_X64)
    constexpr UINT32 targetArchitecture = PROCESSOR_ARCHITECTURE_AMD64;
#else
#error Unsupported installer architecture.
#endif

    PACKAGE_VERSION FindInstalledVersion(PCWSTR packageFamily)
    {
        UINT32 packageCount = 0;
        UINT32 nameBufferLength = 0;
        if (GetPackagesByPackageFamily(packageFamily, &packageCount, nullptr, &nameBufferLength, nullptr)
            != ERROR_INSUFFICIENT_BUFFER)
        {
            return {};
        }

        std::vector<PWSTR> packageNames(packageCount);
        std::vector<wchar_t> nameBuffer(nameBufferLength);
        if (GetPackagesByPackageFamily(
                packageFamily,
                &packageCount,
                packageNames.data(),
                &nameBufferLength,
                nameBuffer.data()) != ERROR_SUCCESS)
        {
            return {};
        }

        PACKAGE_VERSION latest{};
        for (UINT32 index = 0; index < packageCount; ++index)
        {
            alignas(PACKAGE_ID) BYTE identity[sizeof(PACKAGE_ID) + sizeof(wchar_t) * PACKAGE_FULL_NAME_MAX_LENGTH];
            UINT32 identityLength = sizeof(identity);
            if (PackageIdFromFullName(packageNames[index], PACKAGE_INFORMATION_BASIC, &identityLength, identity)
                != ERROR_SUCCESS)
            {
                continue;
            }

            const auto& package = *reinterpret_cast<const PACKAGE_ID*>(identity);
            if (package.processorArchitecture == targetArchitecture && package.version.Version > latest.Version)
            {
                latest = package.version;
            }
        }

        return latest;
    }

    HRESULT WINAPI DetectRuntime(BA_FUNCTIONS_MESSAGE message, LPVOID, LPVOID, LPVOID context)
    {
        if (message == BA_FUNCTIONS_MESSAGE_ONTHEMELOADED)
        {
            return S_OK;
        }

        if (message != BA_FUNCTIONS_MESSAGE_ONDETECTBEGIN)
        {
            return E_NOTIMPL;
        }

        auto& engine = *static_cast<IBootstrapperEngine*>(context);
        const struct
        {
            PCWSTR family;
            PCWSTR variable;
        } packages[] = {
            { L"Microsoft.WindowsAppRuntime.2_8wekyb3d8bbwe", L"WINDOWS_APP_RUNTIME_FRAMEWORK_VERSION" },
            { L"MicrosoftCorporationII.WinAppRuntime.Main.2_8wekyb3d8bbwe", L"WINDOWS_APP_RUNTIME_MAIN_VERSION" },
            { L"MicrosoftCorporationII.WinAppRuntime.Singleton_8wekyb3d8bbwe", L"WINDOWS_APP_RUNTIME_SINGLETON_VERSION" }
        };

        for (const auto& package : packages)
        {
            const auto version = FindInstalledVersion(package.family);
            wchar_t value[24];
            const auto formatted = StringCchPrintfW(
                value, ARRAYSIZE(value), L"%hu.%hu.%hu.%hu",
                version.Major, version.Minor, version.Build, version.Revision);
            if (FAILED(formatted))
            {
                return formatted;
            }

            const auto result = engine.SetVariableVersion(package.variable, value);
            if (FAILED(result))
            {
                return result;
            }
        }

        return S_OK;
    }
}

extern "C" __declspec(dllexport) HRESULT WINAPI BAFunctionsCreate(
    const BA_FUNCTIONS_CREATE_ARGS* args, BA_FUNCTIONS_CREATE_RESULTS* results)
{
    results->pfnBAFunctionsProc = DetectRuntime;
    results->pvBAFunctionsProcContext = args->pEngine;
    return S_OK;
}
