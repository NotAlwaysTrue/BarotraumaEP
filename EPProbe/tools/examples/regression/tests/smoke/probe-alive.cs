// test: The main loop is ticking and eval returns a value
// side: client
// needs: any

return Timing.TotalTime > 0 ? "PASS" : "FAIL: Timing.TotalTime is " + Timing.TotalTime;
