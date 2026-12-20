# Bomberman (host-client)

A simple Bomberman for up to four players. Add `Scenes/Bomberman` to the build's scene list (each client sandbox
loads its own copy), open it, press Play, then start a host and add clients from the panel. WASD or the arrow keys
move; Space plants a bomb.

The server spawns `Bomberman Player` for each player, builds a random level of `DestroyableBlock`s and `Power Up`s,
and runs the rounds: the last player standing scores and a new level starts. Each client predicts its own
`CharacterController` and the bombs it plants, which are spawned with a `predictionKey`; the server explodes them.
