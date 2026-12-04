# Lantern Key potion reward regression

Build this probe with `-p:FrozenRuntimeDir=<frozen 0.114.0 headless runtime>`. Run it in an isolated, memory-capped host with the frozen runtime directory, a copied Lantern Key event replay save, and the CombatSolver DLL under test. The replay save lives outside the repository.

```text
dotnet LanternRewardProbe.dll <frozen runtime> <copied event save> <CombatSolver.dll>
```

The probe restores the event through the native loader and enters the Mysterious Knight fight. It calls the product forecast twice, verifies that the reward RNG, odds, deck, stored relic cards, room rewards and synchronizer remain stable, and compares the prediction with native settlement. Exit 1 indicates a forecast mismatch. Exit 2 indicates an invalid fixture, failed setup, or a state mutation.
