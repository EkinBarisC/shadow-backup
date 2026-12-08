# Pester 5 tests for Release.psm1 (the release workflow's rules), run by the lint workflow: Invoke-Pester -Path scripts/ci
BeforeAll {
    Import-Module (Join-Path $PSScriptRoot 'Release.psm1') -Force
}

Describe 'Get-ReleaseVersion' {
    It 'takes <Version> from the tag <Tag>' -ForEach @(
        @{ Tag = 'v1.0.0'; Version = '1.0.0'; Core = '1.0.0'; PreRelease = '' }
        @{ Tag = 'v1.2.3'; Version = '1.2.3'; Core = '1.2.3'; PreRelease = '' }
        @{ Tag = 'v10.20.30'; Version = '10.20.30'; Core = '10.20.30'; PreRelease = '' }
        @{ Tag = 'v1.0.0-rc.1'; Version = '1.0.0-rc.1'; Core = '1.0.0'; PreRelease = 'rc.1' }
        @{ Tag = 'v0.9.0-test.2'; Version = '0.9.0-test.2'; Core = '0.9.0'; PreRelease = 'test.2' }
        @{ Tag = 'v2.0.0-alpha-1.x'; Version = '2.0.0-alpha-1.x'; Core = '2.0.0'; PreRelease = 'alpha-1.x' }
        @{ Tag = 'refs/tags/v1.2.3-beta'; Version = '1.2.3-beta'; Core = '1.2.3'; PreRelease = 'beta' }
    ) {
        $release = Get-ReleaseVersion -Tag $Tag
        $release.Version | Should -BeExactly $Version
        $release.Core | Should -BeExactly $Core
        $release.PreRelease | Should -BeExactly $PreRelease
    }

    It 'makes a pre-release only of a tag with a pre-release suffix' {
        (Get-ReleaseVersion -Tag 'v1.0.0').IsPreRelease | Should -BeFalse
        (Get-ReleaseVersion -Tag 'v1.0.0-rc.1').IsPreRelease | Should -BeTrue
    }

    It 'refuses the tag <_>' -ForEach @(
        '1.2.3'
        'v1.2'
        'v1.2.3.4'
        'v01.2.3'
        'v1.02.3'
        'v1.2.3-'
        'v1.2.3-rc..1'
        'v1.2.3-rc.01'
        'v1.2.3+build.5'
        'v1.2.3-rc.1+build.5'
        'V1.2.3'
        'v1.2.3 '
        'release-1.2.3'
    ) {
        { Get-ReleaseVersion -Tag $_ } | Should -Throw '*not a release tag*'
    }
}

Describe 'Get-ReleaseAssetName' {
    It 'names the <Kind> for <Architecture> <Expected>' -ForEach @(
        @{ Kind = 'Msi'; Architecture = 'x64'; Expected = 'ShadowBackup-1.0.0-rc.1-x64.msi' }
        @{ Kind = 'Msi'; Architecture = 'arm64'; Expected = 'ShadowBackup-1.0.0-rc.1-arm64.msi' }
        @{ Kind = 'Cli'; Architecture = 'x64'; Expected = 'shadow-backup-cli-1.0.0-rc.1-win-x64.zip' }
        @{ Kind = 'Cli'; Architecture = 'arm64'; Expected = 'shadow-backup-cli-1.0.0-rc.1-win-arm64.zip' }
    ) {
        Get-ReleaseAssetName -Version '1.0.0-rc.1' -Kind $Kind -Architecture $Architecture | Should -BeExactly $Expected
    }

    It 'names the six assets of a release' {
        Get-ReleaseAssetName -Version '1.2.3' | Should -Be @(
            'ShadowBackup-1.2.3-x64.msi'
            'ShadowBackup-1.2.3-arm64.msi'
            'shadow-backup-cli-1.2.3-win-x64.zip'
            'shadow-backup-cli-1.2.3-win-arm64.zip'
        )
    }
}

Describe 'SHA256SUMS' {
    BeforeEach {
        $directory = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid())
        New-Item -ItemType Directory -Path $directory | Out-Null
        [IO.File]::WriteAllText((Join-Path $directory 'a.msi'), 'abc')
        [IO.File]::WriteAllText((Join-Path $directory 'b.zip'), '')
    }
    AfterEach {
        Remove-Item -LiteralPath $directory -Recurse -Force
    }

    It "writes sha256sum's format: lowercase hash, two spaces, the name, LF line endings, sorted by name" {
        $sums = New-Sha256Sums -Directory $directory -Name 'b.zip', 'a.msi'

        $sums | Should -Be (Join-Path $directory 'SHA256SUMS')
        [IO.File]::ReadAllText($sums) | Should -BeExactly (
            "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad  a.msi`n" +
            "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855  b.zip`n")
    }

    It 'verifies the files it lists' {
        $sums = New-Sha256Sums -Directory $directory -Name 'a.msi', 'b.zip'
        Test-Sha256Sums -Sums $sums -Directory $directory -Name 'a.msi', 'b.zip' | Should -BeNullOrEmpty
    }

    It 'reports a file whose content changed' {
        $sums = New-Sha256Sums -Directory $directory -Name 'a.msi', 'b.zip'
        [IO.File]::WriteAllText((Join-Path $directory 'a.msi'), 'abd')
        Test-Sha256Sums -Sums $sums -Directory $directory -Name 'a.msi', 'b.zip' | Should -Match 'a\.msi.*does not match'
    }

    It 'reports a file it should list but does not' {
        $sums = New-Sha256Sums -Directory $directory -Name 'a.msi'
        Test-Sha256Sums -Sums $sums -Directory $directory -Name 'a.msi', 'b.zip' | Should -Match 'b\.zip.*not listed'
    }

    It 'reports a listed file that is missing' {
        $sums = New-Sha256Sums -Directory $directory -Name 'a.msi', 'b.zip'
        Remove-Item -LiteralPath (Join-Path $directory 'b.zip')
        Test-Sha256Sums -Sums $sums -Directory $directory -Name 'a.msi', 'b.zip' | Should -Match 'b\.zip.*missing'
    }

    It 'reports a line it does not expect' {
        $sums = New-Sha256Sums -Directory $directory -Name 'a.msi', 'b.zip'
        [IO.File]::AppendAllText($sums, "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855  c.exe`n")
        Test-Sha256Sums -Sums $sums -Directory $directory -Name 'a.msi', 'b.zip' | Should -Match 'c\.exe.*not a release asset'
    }
}

Describe 'Get-ReleaseRefusal' {
    BeforeAll {
        # A repository with main and a side branch that main does not contain.
        $repository = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid())
        New-Item -ItemType Directory -Path $repository | Out-Null
        function Invoke-TestGit { git -C $repository -c user.name=test -c user.email=test@example.invalid @args; if ($LASTEXITCODE) { throw "git $args failed" } }
        Invoke-TestGit init --quiet --initial-branch main
        Invoke-TestGit commit --quiet --allow-empty -m 'feat: first'
        $onMain = (Invoke-TestGit rev-parse HEAD)
        Invoke-TestGit checkout --quiet -b side
        Invoke-TestGit commit --quiet --allow-empty -m 'feat: not on main'
        $offMain = (Invoke-TestGit rev-parse HEAD)
        Invoke-TestGit checkout --quiet main
        Invoke-TestGit commit --quiet --allow-empty -m 'fix: second'
    }
    AfterAll {
        Remove-Item -LiteralPath $repository -Recurse -Force
    }

    It 'allows a release tag on a commit main contains' {
        Get-ReleaseRefusal -Tag 'v1.0.0-rc.1' -Commit $onMain -MainRef main -Repository $repository | Should -BeNullOrEmpty
    }

    It "refuses a commit main does not contain" {
        Get-ReleaseRefusal -Tag 'v1.0.0' -Commit $offMain -MainRef main -Repository $repository | Should -Match 'not on main'
    }

    It "leaves no failing exit code behind for the workflow step that asked" {
        $null = Get-ReleaseRefusal -Tag 'v1.0.0' -Commit $offMain -MainRef main -Repository $repository
        $LASTEXITCODE | Should -Be 0
    }

    It 'refuses a tag that is not a release tag' {
        Get-ReleaseRefusal -Tag 'v1.0' -Commit $onMain -MainRef main -Repository $repository | Should -Match 'not a release tag'
    }

    It 'refuses when main cannot be read' {
        Get-ReleaseRefusal -Tag 'v1.0.0' -Commit $onMain -MainRef nowhere -Repository $repository | Should -Match 'not on nowhere'
    }
}

Describe 'Get-UpgradeBaseline' {
    It 'takes the latest release when it is older than the version being built' {
        $baseline = Get-UpgradeBaseline -LatestTag 'v1.0.0' -Building '1.1.0'
        $baseline.Tag | Should -BeExactly 'v1.0.0'
        $baseline.Version | Should -BeExactly '1.0.0'
    }

    It 'takes none when <Case>' -ForEach @(
        @{ Case = 'the repository has no release yet'; Latest = ''; Building = '1.0.0' }
        @{ Case = 'the latest release is the version being built'; Latest = 'v1.1.0'; Building = '1.1.0' }
        @{ Case = 'the latest release is newer than the version being built'; Latest = 'v2.0.0'; Building = '1.1.0' }
        @{ Case = 'the latest release is a pre-release'; Latest = 'v1.0.0-rc.1'; Building = '1.1.0' }
        @{ Case = 'the latest tag is not a release tag'; Latest = 'nightly'; Building = '1.1.0' }
    ) {
        Get-UpgradeBaseline -LatestTag $Latest -Building $Building | Should -BeNullOrEmpty
    }

    It 'compares versions as numbers, not as text' {
        (Get-UpgradeBaseline -LatestTag 'v1.9.0' -Building '1.10.0').Version | Should -BeExactly '1.9.0'
    }
}
