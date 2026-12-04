# Build Script for Rotina Clone Enterprise Edition
# 1. Restores NuGet packages
# 2. Builds solution in Release mode
# 3. Runs unit tests
# 4. Publishes TRUE Single-File Portable (.exe único em .\publish_portable\RotinaClone.exe)
# 5. Publishes optional CLI/Service tools into .\publish_installer\
# 6. Compiles Inno Setup Installer (.\publish_release\RotinaClone_Setup_1.1.0.exe)

$ErrorActionPreference = "Stop"
$logPath = "log.txt"
$startTime = [System.Diagnostics.Stopwatch]::StartNew()

function Log-Message {
    param (
        [string]$Message,
        [string]$Type = "INFO"
    )
    $timestamp = Get-Date -Format "yyyy-MM-dd HH:mm:ss"
    $formattedMessage = "[$timestamp] [$Type] $Message"
    Write-Host $formattedMessage
    $formattedMessage | Out-File -FilePath $logPath -Append -Encoding utf8
}

Clear-Content -Path $logPath -ErrorAction SilentlyContinue
Log-Message "Iniciando compilação do Rotina Clone Enterprise Edition..."

try {
    # Step 1: Restore Dependencies
    Log-Message "Passo 1/6: Restaurando dependências do NuGet..."
    $restoreOutput = dotnet restore RotinaClone.sln -r win-x64 2>&1
    if ($LASTEXITCODE -ne 0) {
        Log-Message "ERROR during restore: $restoreOutput" "ERROR"
        exit 1
    }
    Log-Message "Dependências restauradas com sucesso."

    # Step 2: Compile Solution
    Log-Message "Passo 2/6: Compilando solução em modo Release..."
    $buildOutput = dotnet build RotinaClone.sln -c Release --no-restore 2>&1
    if ($LASTEXITCODE -ne 0) {
        Log-Message "ERROR during build: $buildOutput" "ERROR"
        exit 1
    }
    Log-Message "Compilação da solução concluída com sucesso."

    # Step 3: Run Unit Tests
    Log-Message "Passo 3/6: Executando testes unitários..."
    $testOutput = dotnet test RotinaClone.Tests/RotinaClone.Tests.csproj -c Release --no-build 2>&1
    Log-Message "dotnet test output: $testOutput"
    if ($LASTEXITCODE -ne 0) {
        Log-Message "ERROR during tests: $testOutput" "ERROR"
        exit 1
    }
    Log-Message "Testes unitários executados e aprovados."

    # Step 4: Publish TRUE Single-File Portable Executable (APENAS 1 FICHEIRO .exe)
    Log-Message "Passo 4/6: Publicando executável portátil Single-File (apenas 1 ficheiro .exe)..."
    $portableFolder = "publish_portable"
    if (Test-Path $portableFolder) {
        Remove-Item -Recurse -Force $portableFolder
    }
    New-Item -ItemType Directory -Force -Path $portableFolder | Out-Null

    dotnet publish RotinaClone.App/RotinaClone.App.csproj `
        -c Release `
        -r win-x64 `
        --self-contained true `
        --no-restore `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:IncludeAllContentForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true `
        -p:PublishReadyToRun=false `
        -p:DebugType=none `
        -p:DebugSymbols=false `
        -o $portableFolder 2>&1 | ForEach-Object { Log-Message "publish portable: $_" }

    if ($LASTEXITCODE -ne 0) {
        Log-Message "ERROR during portable app publish" "ERROR"
        exit 1
    }

    # Ensure strictly ONLY the single .exe remains in publish_portable
    Get-ChildItem -Path $portableFolder -Force | Where-Object { $_.Name -ne "RotinaClone.exe" } | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue

    $portableFiles = @(Get-ChildItem -Path $portableFolder -Recurse -File)
    if ($portableFiles.Count -ne 1 -or $portableFiles[0].Name -ne "RotinaClone.exe") {
        Log-Message "ERRO: publish_portable deve conter apenas RotinaClone.exe, mas contém $($portableFiles.Count) ficheiros." "ERROR"
        exit 1
    }
    $portableSizeMB = [math]::Round($portableFiles[0].Length / 1MB, 2)
    Log-Message "Portable Single-File gerado com sucesso: .\$portableFolder\RotinaClone.exe ($portableSizeMB MB - ficheiro único!)"

    # Step 5: Publish optional CLI & Service for Inno Setup installer into a separate staging folder
    Log-Message "Passo 5/6: Publicando componentes adicionais (CLI e Service) para o instalador..."
    $installerStaging = "publish_installer"
    if (Test-Path $installerStaging) {
        Remove-Item -Recurse -Force $installerStaging
    }
    New-Item -ItemType Directory -Force -Path $installerStaging | Out-Null

    dotnet publish RotinaClone.CLI/RotinaClone.CLI.csproj `
        -c Release -r win-x64 --self-contained true --no-restore `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
        -p:DebugType=none -p:DebugSymbols=false `
        -o $installerStaging 2>&1 | Out-Null

    dotnet publish RotinaClone.Service/RotinaClone.Service.csproj `
        -c Release -r win-x64 --self-contained true --no-restore `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
        -p:DebugType=none -p:DebugSymbols=false `
        -o $installerStaging 2>&1 | Out-Null

    # Step 6: Compile Inno Setup Installer
    Log-Message "Passo 6/6: Compilando instalador profissional (Inno Setup)..."
    $isccPaths = @(
        "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
        "C:\Program Files\Inno Setup 6\ISCC.exe",
        "C:\Program Files (x86)\Inno Setup 5\ISCC.exe",
        "C:\Program Files\Inno Setup 5\ISCC.exe"
    )

    $isccPath = $null
    foreach ($path in $isccPaths) {
        if (Test-Path $path) {
            $isccPath = $path
            break
        }
    }

    if ($isccPath -ne $null) {
        Log-Message "Compilador Inno Setup detetado em: $isccPath"
        $isccOut = & $isccPath setup.iss 2>&1
        if ($LASTEXITCODE -ne 0) {
            Log-Message "ERRO ao compilar setup.iss: $isccOut" "ERROR"
            exit 1
        }
        Log-Message "Instalador Inno Setup compilado com sucesso na pasta .\publish_release"
    } else {
        Log-Message "Compilador Inno Setup (ISCC.exe) não foi localizado. Pode compilar setup.iss manualmente com o Inno Setup." "WARNING"
    }

    $startTime.Stop()
    $duration = $startTime.Elapsed
    Log-Message "-------------------------------------------------"
    Log-Message "ESTADO FINAL DA BUILD: SUCESSO"
    Log-Message "Portable (Ficheiro Único): .\publish_portable\RotinaClone.exe ($portableSizeMB MB)"
    Log-Message "Instalador Inno Setup:     .\publish_release\RotinaClone_Setup_1.1.0.exe"
    Log-Message "Tempo de Compilação:       $($duration.Minutes)m $($duration.Seconds)s"
    Log-Message "-------------------------------------------------"
}
catch {
    $startTime.Stop()
    $duration = $startTime.Elapsed
    Log-Message "ERRO OCORRIDO DURANTE A COMPILAÇÃO: $_" "ERROR"
    Log-Message "ESTADO FINAL DA BUILD: FALHOU ($($duration.Minutes)m $($duration.Seconds)s)" "ERROR"
    exit 1
}
