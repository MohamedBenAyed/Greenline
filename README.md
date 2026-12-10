# Pulse

**Extension VS Code de tests unitaires en continu pour les développeurs .NET.**

Pulse apporte dans VS Code l'expérience de NCrunch / Live Unit Testing de Visual Studio : à chaque sauvegarde, il compile, lance les tests impactés et montre, ligne par ligne, quels tests couvrent ton code et s'ils passent.

- **Tests en continu** : à chaque sauvegarde, build incrémental puis tests. Pastilles vertes / rouges / grises dans la marge, résultats dans le Test Explorer.
- **Couverture par test** : en survolant une ligne, tu vois *quels* tests l'exécutent (✓/✗), et tu peux ouvrir ou lancer chacun d'eux (`Ctrl+Alt+T`).
- **Analyse d'impact** : après le premier run complet, seuls les tests touchés par ta modification sont relancés (plus les tests en échec et les nouveaux). Les projets de test tournent en parallèle.
- **Sans toucher à ton projet** : tout se passe dans une copie (shadow copy). Tes `bin/obj` ne sont jamais modifiés.

Frameworks : xUnit, NUnit, MSTest (via VSTest / `dotnet test`), projets .NET 8 et plus.

---

## Architecture

```
VS Code (TypeScript)                          Pulse.Engine (C#, process séparé)
┌──────────────────────────┐   JSON lines     ┌──────────────────────────────────────────┐
│ FileSystemWatcher        │ ── changed ────▶ │ 1. Shadow copy (dossier temp)             │
│ Test Explorer            │ ── runTests ───▶ │ 2. dotnet build (incrémental)             │
│ Pastilles + survol       │ ◀── state ────── │ 3. Instrumentation Mono.Cecil             │
│ Barre d'état, Problèmes  │ ◀── status ───── │ 4. Sélection des tests impactés (V3)      │
└──────────────────────────┘   stdin/stdout   │ 5. dotnet test X.dll + startup hook       │
                                              │ 6. TRX + hits → couverture par test       │
                                              └──────────────────────────────────────────┘
                                                         │ DOTNET_STARTUP_HOOKS
                                                         ▼
                                              Pulse.Runtime (dans le test host)
                                              Tracker.EnterTest("Ns.Classe.Methode")
                                              Tracker.Hit(pointId)
```

| Dossier | Contenu |
|---|---|
| `engine/src/Pulse.Engine` | Moteur : synchro, build, instrumentation Cecil, runs, TRX, impact |
| `engine/src/Pulse.Runtime` | Tracker injecté dans les tests (netstandard2.0, aucune dépendance) |
| `extension/` | Extension VS Code (TypeScript) |
| `samples/Calculator` | Petit projet xUnit pour essayer |

### Comment marche la couverture par test (le cœur de NCrunch)

1. Après chaque build, le moteur réécrit les DLL du dossier de sortie du projet de test (Mono.Cecil) :
   - avant chaque *sequence point* (≈ chaque instruction) : `Tracker.Hit(id)`, où l'id correspond à `(fichier, ligne)` ;
   - au début de chaque `[Fact]`, `[Theory]`, `[Test]`, `[TestCase]`, `[TestMethod]`… : `Tracker.EnterTest("Ns.Classe.Methode")`.
2. `dotnet test` est lancé avec `DOTNET_STARTUP_HOOKS=Pulse.Runtime.dll`. Le hook permet au runtime de trouver le tracker.
3. Le test en cours est gardé dans un `AsyncLocal`, qui suit les `async/await` : chaque `Hit` est donc attribué au bon test.
4. Le tracker écrit `hits-{pid}.txt`, que le moteur croise avec le fichier TRX pour obtenir *test → lignes* et *ligne → tests*.

### Analyse d'impact (V3)

Quand un `.cs` change, le moteur lance :
- les tests dont le dernier run a exécuté une ligne de ce fichier ;
- les tests déclarés dans ce fichier ;
- les tests en échec ou jamais lancés.

Une modification d'un `.csproj`, `.props`, `.json`… relance tous les tests. Avec `pulse.runImpactedOnly: false`, tout est relancé à chaque fois.

---

## Prérequis

- **SDK .NET 8+** (`dotnet --list-sdks`)
- **Node.js 18+** (`node -v`)
- **VS Code 1.85+**

## Construire

```powershell
# Windows
.\build.ps1
```
```bash
# macOS / Linux
./build.sh
```

Résultat : `pulse-0.1.0.vsix` à la racine.

Le `.vsix` est aussi joint à chaque [release GitHub](https://github.com/MohamedBenAyed/Pulse/releases) (construit par GitHub Actions).

## Installer l'extension en local

**Option A, en ligne de commande**
```bash
code --install-extension pulse-0.1.0.vsix
```

**Option B, depuis l'interface de VS Code**
Vue Extensions (`Ctrl+Shift+X`) → menu `…` en haut à droite → **Install from VSIX…** → choisir le `.vsix`.

**Option C, en mode développement (pour déboguer l'extension)**
1. Construire le moteur une fois : `dotnet publish engine/src/Pulse.Engine -c Release -o extension/engine`
2. Ouvrir le dossier `extension/` dans VS Code, puis lancer `npm install`
3. Appuyer sur **F5** : une deuxième fenêtre VS Code (*Extension Development Host*) s'ouvre sur `samples/Calculator`.

Pour désinstaller : vue Extensions → Pulse → Uninstall (ou `code --uninstall-extension mohamedbenayed.pulse`).

## Essayer

1. Ouvre `samples/Calculator` dans VS Code.
2. La barre d'état affiche `Pulse` avec une icône qui tourne (copie, build, run).
3. Ouvre `src/Calculator/PriceCalculator.cs` :
   - 🟢 pastille verte = ligne couverte par des tests qui passent,
   - 🔴 rouge = ligne couverte par au moins un test en échec,
   - ⚪ grise = aucun test ne l'exécute (`WithVat`).
4. Survole une pastille : tu vois la liste des tests, avec des liens pour les ouvrir ou les lancer.
5. Décommente le test `WithVat_adds_twenty_percent` et sauvegarde : il échoue (121 ≠ 120) et les pastilles passent au rouge. Corrige en `120m`.

## Commandes

| Commande | Raccourci |
|---|---|
| Pulse: Show tests covering this line | `Ctrl+Alt+T` |
| Pulse: Run all tests | `Ctrl+Alt+R` |
| Pulse: Run tests covering this line | menu contextuel |
| Pulse: Pause / resume automatic runs | barre d'état |
| Pulse: Show / hide coverage markers | barre d'état |
| Pulse: Restart engine / Show output | barre d'état |
| Pulse: Clean shadow copy and restart | barre d'état |

## Paramètres

| Paramètre | Défaut | Rôle |
|---|---|---|
| `pulse.autoRun` | `true` | Build et tests à chaque sauvegarde |
| `pulse.runImpactedOnly` | `true` | V3 : uniquement les tests impactés |
| `pulse.solution` | `""` | `.sln`/`.slnx` à construire (sinon détection auto) |
| `pulse.maxParallelProjects` | `2` | Nombre de projets de test lancés en parallèle |
| `pulse.debounceMs` | `600` | Délai après la dernière sauvegarde |
| `pulse.showUncovered` | `true` | Afficher les pastilles grises |
| `pulse.shadowRoot` | temp | Dossier de la shadow copy |

## Sécurité

Pulse **compile et exécute le code du dossier ouvert** (MSBuild, tests). Comme pour NCrunch, n'ouvre avec Pulse que du code en lequel tu as confiance. Protections en place :

- **Workspace Trust** : l'extension est désactivée en mode restreint. Elle ne démarre qu'après « Trust this folder ».
- **Paramètres sensibles en scope `machine`** : `pulse.dotnetPath`, `pulse.enginePath` et `pulse.shadowRoot` ne peuvent pas être imposés par le `.vscode/settings.json` d'un dépôt.
- **Shadow copy protégée** : Pulse n'écrit et ne supprime que dans un dossier qu'il a créé (fichier marqueur `.pulse-shadow`). Il refuse une racine de disque, un dossier qui chevauche le workspace ou un dossier non vide qui n'est pas à lui. Sous Linux/macOS, le dossier est lisible par ton utilisateur seulement.
- **Survol** : seules les commandes `pulse.goToTest` et `pulse.runTest` peuvent être déclenchées depuis les liens.
- **Pas de réseau** : aucune télémétrie, aucun port ouvert. L'extension et le moteur communiquent par stdin/stdout.
- `DOTNET_STARTUP_HOOKS` n'est défini que pour le process `dotnet test` lancé par Pulse.

La shadow copy contient une copie de ton dépôt (y compris d'éventuels fichiers de configuration). La commande **Pulse: Clean shadow copy and restart** la supprime.

## Limites actuelles

- Le déclenchement se fait **à la sauvegarde** (NCrunch travaille aussi sur les fichiers non sauvegardés).
- Les projets de test doivent fonctionner avec `dotnet test X.dll` (VSTest : xUnit v2/v3, NUnit, MSTest). Le mode pur Microsoft.Testing.Platform (TUnit, `dotnet test` en mode MTP) n'est pas encore géré.
- Les projets de test .NET Framework (net4x) ne sont pas gérés (les startup hooks n'existent que sur .NET Core / .NET 5+).
- Les tests hérités d'une classe de base abstraite ne sont pas reliés à leur source.
- Le code exécuté hors d'un test (constructeurs du *premier* test, fixtures statiques) est attribué au dernier test démarré.
- Pour déboguer un test, utilise C# Dev Kit : Pulse ne fait que lancer les tests.
- Les builds qui ont besoin de `.git` (GitVersion, Nerdbank) échouent dans la shadow copy, car `.git` n'y est pas copié.

## Dépannage

- **Vue Output → "Pulse"** : tous les logs du moteur (copie, build, instrumentation, `dotnet test`).
- Les erreurs de build apparaissent dans la vue **Problems** (source « Pulse »).
- Shadow copy : `%TEMP%\pulse\<nom>-<hash>\` (Windows) ou `/tmp/pulse/…`. Pour repartir de zéro : **Pulse: Clean shadow copy and restart**.

## Pistes pour la suite

- Travailler sur les fichiers non sauvegardés (écrire le contenu de l'éditeur dans la shadow copy).
- Impact à la ligne plutôt qu'au fichier, avec un diff des méthodes via Roslyn.
- Profil « Run with Coverage » natif, via l'API Test Coverage de VS Code.
- Profil Debug (attacher le débogueur C# au test host).
- Support de Microsoft.Testing.Platform (une extension MTP à la place du startup hook).
