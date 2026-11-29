$asmEng = [Reflection.Assembly]::LoadFrom((Resolve-Path "csharp_bridge/libs/Engine.dll"))
$asmSc = [Reflection.Assembly]::LoadFrom((Resolve-Path "csharp_bridge/libs/Survivalcraft.dll"))

$t = $asmSc.GetType("Game.ComponentSpawn")
Write-Host "=== ComponentSpawn Members ==="
foreach ($m in $t.GetMembers([Reflection.BindingFlags]"Public,NonPublic,Instance,Static")) {
    Write-Host "$($m.MemberType): $($m.ToString())"
}

$tIntro = $asmSc.GetType("Game.ComponentIntro")
Write-Host "=== ComponentIntro Members ==="
foreach ($m in $tIntro.GetMembers([Reflection.BindingFlags]"Public,NonPublic,Instance,Static")) {
    Write-Host "$($m.MemberType): $($m.ToString())"
}
