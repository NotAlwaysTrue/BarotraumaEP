// test: EP: a ranged attack whose AimWithLimbs indices are all out of range does not throw in UpdateLimbAttack
// side: server
// needs: round

//// step
// Two crawlers: the first attacks the second.
var pos = Submarine.MainSub != null ? Submarine.MainSub.WorldPosition : Vector2.Zero;
P.SpawnChar("crawler", pos, null, null);
P.SpawnChar("crawler", pos + new Vector2(300, 0), null, null);
return "queued";

//// step wait=0.5
var crawlers = Character.CharacterList.Where(c => !c.Removed && c.SpeciesName == "crawler").Take(2).ToList();
if (crawlers.Count < 2) { return "FAIL: expected 2 crawlers, found " + crawlers.Count; }
var attacker = crawlers[0];
var target = crawlers[1];
var ai = attacker.AIController as EnemyAIController;
if (ai == null) { return "FAIL: attacker has no EnemyAIController"; }
var limb = attacker.AnimController.Limbs.FirstOrDefault(l => l.attack != null);
if (limb == null) { return "FAIL: crawler has no attack limb"; }
var attack = limb.attack;

bool oldRanged = attack.Ranged;
float oldAngle = attack.RequiredAngleToShoot;
var oldIndices = attack.AimWithLimbIndices.ToList();
string outcome;
try
{
    attack.Ranged = true;
    attack.RequiredAngleToShoot = 10;
    attack.AimWithLimbIndices.Clear();
    attack.AimWithLimbIndices.Add(attacker.AnimController.Limbs.Length + 100);
    P.Set(ai, "AttackLimb", limb);
    ai.SelectTarget(target.AiTarget);
    try
    {
        P.Call(ai, "UpdateLimbAttack", 0.016f, target.SimPosition, (IDamageable)target, -1f, (Limb)null);
        outcome = "PASS: UpdateLimbAttack did not throw";
    }
    catch (Exception e)
    {
        var inner = e is System.Reflection.TargetInvocationException && e.InnerException != null ? e.InnerException : e;
        outcome = "FAIL: UpdateLimbAttack threw " + inner.GetType().Name + ": " + inner.Message;
    }
}
finally
{
    attack.Ranged = oldRanged;
    attack.RequiredAngleToShoot = oldAngle;
    attack.AimWithLimbIndices.Clear();
    attack.AimWithLimbIndices.AddRange(oldIndices);
    foreach (var c in crawlers) { c.Remove(); }
}
return outcome;
