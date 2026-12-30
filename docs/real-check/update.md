# Update

**What it does:** the **Update** button downloads the newest release, checks it, swaps it in and restarts Bar Tab.

**Ways in:** the button appears at the top of the flyout when GitHub has a newer release than the running copy.

**Try it** after a release, in the installed copy one version behind

1. Note the version, the settings file and the size of the log.
2. Switch **Daily update check** off and on in **General**, which asks GitHub at once.
3. Go back to the cards. **Update** is at the top, left of the refresh button.
4. Press it. Within about 10 seconds Bar Tab closes and comes back.
   - The file version is the new one, and its SHA-256 is the one GitHub shows for the release.
   - `BarTab.exe.old` and `BarTab.exe.new` are gone.
   - The settings are unchanged except the time of the last update check.
   - The log ends with `exit: update to <version>`.

**Stand-ins:** the unit tests check the digest, the allowed address and the file type with made-up data. With `BARTAB_NETWORK_TESTS=1` one of them downloads a real old release.

**Traps:** a test copy is replaced by the released program too, so try this only where that is wanted.
