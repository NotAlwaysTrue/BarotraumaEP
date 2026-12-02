# 场景搭建

沙盒测试回合里搭建场景的做法（开洞、灌水、怪物、AI、内存）。通用，但只在需要这些场景时才查。要稳定的大量进水场景, 用 `P.EP.Stress` (见 [../EP.md](../EP.md)).

- 沙盒里没有前哨 NPC 和海盗任务；主艇传到前哨对接口会触发"到达关卡终点"结束回合。这类场景走测试战役（见 [../Campaign.md](../Campaign.md)），或列进人工清单。
- 开洞：`Structure.AddDamage(section, MaxHealth*2)`；船员会很快修补并排水，3 秒内读水量。沙盒开局时有些舱已满水，先 `Structure.SetDamage(i,0)` + `Hull.WaterVolume=0` 清理。
- 灌满舱室只用 `hull.WaterVolume = hull.Volume`，排空用 0；测试回合里潜艇没有关卡，水多了整艘艇会上下漂，不影响结果。
- 生成怪物放在船附近会被船员很快打死；限制数量的测试会因此数量偏少，把怪物放远一些。
- 人类 AI 会收起手里的物品：给 AI 人类拿武器测射击要先 `AIController.Enabled=false`，用 `body.Dir` 加 `SetTransformIgnoreContacts` 控制方向，再 `RangedWeapon.Use`（需要 `SetInput(Aim)`）。
- 回合里内存会明显上涨, 长测试用 `/ping` 看 `memory`.
