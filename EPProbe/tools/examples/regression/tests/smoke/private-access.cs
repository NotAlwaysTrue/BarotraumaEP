// test: Eval can read private game state, and P.Vars survives between steps
// side: client
// needs: any

//// step
// Entity.dictionary is private; reading it proves the snippet compiles with access to non-public members.
P.Vars["example.count"] = P.Get(typeof(Entity), "dictionary") != null ? 1 : 0;
return "stored";

//// step
// A value stored by the previous step is still there. Remove what the test added.
bool had = P.Vars.TryRemove("example.count", out object value);
return had && (int)value == 1 ? "PASS" : "FAIL: value from the previous step was " + (had ? value : "missing");
