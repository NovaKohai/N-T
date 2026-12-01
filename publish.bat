@echo off
setlocal EnableExtensions EnableDelayedExpansion
chcp 65001 >nul
cd /d "%~dp0"
title N^&T Release Publisher

set "USE_TESTS=0"
set "NO_PAUSE=0"
set "PASS_ARGS="

:parse_args
if "%~1"=="" goto args_done
if /i "%~1"=="--help" goto show_help
if /i "%~1"=="-h" goto show_help
if "%~1"=="/?" goto show_help
if /i "%~1"=="--with-tests" (
    set "USE_TESTS=1"
    shift
    goto parse_args
)
if /i "%~1"=="-WithTests" (
    set "USE_TESTS=1"
    shift
    goto parse_args
)
if /i "%~1"=="--no-pause" (
    set "NO_PAUSE=1"
    shift
    goto parse_args
)
if /i "%~1"=="-NoPause" (
    set "NO_PAUSE=1"
    shift
    goto parse_args
)
set "PASS_ARGS=!PASS_ARGS! "%~1""
shift
goto parse_args

:args_done
if not exist "scripts\publish-update.ps1" (
    echo [ERROR] Missing scripts\publish-update.ps1 in "%cd%".
    if "!NO_PAUSE!"=="0" pause
    exit /b 1
)

echo.
echo ====================================================================
echo                 N^&T All-in-One Release Publisher
echo ====================================================================
if "!USE_TESTS!"=="1" (
    echo  Mode: Full release gate ^(with tests^)
    set "SKIP_FLAG="
) else (
    echo  Mode: Fast publish ^(-SkipTests^)  ^|  Use --with-tests for full gate
    set "SKIP_FLAG=-SkipTests"
)
echo.

powershell -NoProfile -ExecutionPolicy Bypass -File "scripts\publish-update.ps1" %SKIP_FLAG% %PASS_ARGS%
set "EXIT_CODE=%errorlevel%"

if not "%EXIT_CODE%"=="0" (
    echo.
    echo ====================================================================
    echo  [ERROR] Release publishing failed ^(exit code %EXIT_CODE%^).
    echo ====================================================================
    echo.
    if "!NO_PAUSE!"=="0" pause
    exit /b %EXIT_CODE%
)

echo.
echo ====================================================================
echo  [DONE] All steps completed successfully!
echo ====================================================================
echo.
if "!NO_PAUSE!"=="0" pause
exit /b 0

:show_help
echo.
echo Usage: publish.bat [options] [extra publish-update.ps1 args]
echo.
echo Options:
echo   --with-tests   Run full test suite ^(omits -SkipTests^)
echo   --no-pause     Exit immediately without waiting for key press
echo   --help, -h     Show this help message
echo.
exit /b 0
