param(
    [string]$Sdk = $(if ($env:ANDROID_HOME) { $env:ANDROID_HOME } else { Join-Path $env:LOCALAPPDATA 'Android\Sdk' }),
    [string]$Jdk = $env:JAVA_HOME,
    [string]$KeyStore = (Join-Path $env:USERPROFILE '.android\debug.keystore')
)
$ErrorActionPreference = 'Stop'
if (-not $Jdk) { throw 'Set JAVA_HOME or pass -Jdk (JDK 17+).' }
$env:JAVA_HOME = $Jdk
$env:Path = (Join-Path $Jdk 'bin') + ';' + $env:Path
$bin = Join-Path $Sdk 'build-tools\35.0.0'
$platform = Join-Path $Sdk 'platforms\android-35'
$build = Join-Path $PSScriptRoot 'build'
$work = Join-Path $build ([guid]::NewGuid().ToString('N'))
$generated = Join-Path $work 'generated'
$classes = Join-Path $work 'classes'
New-Item -ItemType Directory -Force -Path $generated,$classes | Out-Null
$android = Join-Path $platform 'android.jar'
$aidl = Join-Path $PSScriptRoot 'aidl'

function Invoke-Checked([string]$Program, [string[]]$Arguments) {
    & $Program @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Program failed ($LASTEXITCODE)." }
}

foreach ($file in Get-ChildItem $aidl -Filter '*.aidl' -Recurse) {
    Invoke-Checked (Join-Path $bin 'aidl.exe') @('-p', (Join-Path $platform 'framework.aidl'), '-I', $aidl, '-o', $generated, $file.FullName)
}
$sources = @(Get-ChildItem (Join-Path $PSScriptRoot 'src'),$generated -Recurse -Filter '*.java' | ForEach-Object FullName)
Invoke-Checked 'javac.exe' (@('-encoding','UTF-8','--release','8','-classpath',$android,'-d',$classes) + $sources)
$bytecode = @(Get-ChildItem $classes -Recurse -Filter '*.class' | ForEach-Object FullName)
Invoke-Checked (Join-Path $bin 'd8.bat') (@('--lib',$android,'--min-api','26','--output',$work) + $bytecode)
$raw = Join-Path $work 'base.apk'
Invoke-Checked (Join-Path $bin 'aapt2.exe') @('link','-I',$android,'--manifest',(Join-Path $PSScriptRoot 'AndroidManifest.xml'),'-o',$raw)
Push-Location $work
try { Invoke-Checked 'jar.exe' @('uf',$raw,'classes.dex') }
finally { Pop-Location }
$aligned = Join-Path $work 'aligned.apk'
Invoke-Checked (Join-Path $bin 'zipalign.exe') @('-f','4',$raw,$aligned)
if (-not (Test-Path -LiteralPath $KeyStore)) {
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $KeyStore) | Out-Null
    Invoke-Checked 'keytool.exe' @('-genkeypair','-keystore',$KeyStore,'-storepass','android','-keypass','android',
        '-alias','androiddebugkey','-dname','CN=Android Debug,O=Android,C=US','-keyalg','RSA','-keysize','2048','-validity','10000')
}
$apk = Join-Path $build 'RewardTime-debug.apk'
Invoke-Checked (Join-Path $bin 'apksigner.bat') @('sign','--ks',$KeyStore,'--ks-pass','pass:android','--ks-key-alias','androiddebugkey','--out',$apk,$aligned)
Invoke-Checked (Join-Path $bin 'apksigner.bat') @('verify',$apk)
Write-Output $apk
