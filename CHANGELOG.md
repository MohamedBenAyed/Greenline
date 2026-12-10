# Changelog

## v0.1.0 — 10/12/2026

Première version publique de Pulse, extension VS Code de tests unitaires en continu pour .NET.

### Fonctionnalités
- Build et tests automatiques à chaque sauvegarde (shadow copy, build incrémental).
- Pastilles de couverture dans la marge : vert (tests qui passent), rouge (au moins un test en échec), gris (non couvert).
- Couverture **par test** : survol d'une ligne → tests qui l'exécutent, avec liens pour ouvrir ou lancer ; `Ctrl+Alt+T`.
- Analyse d'impact : après le premier run, seuls les tests impactés tournent ; projets de test en parallèle.
- Intégration au Test Explorer de VS Code, erreurs de build dans la vue Problems, barre d'état.

### Sécurité
- Workspace Trust : désactivée dans les dossiers non approuvés.
- `pulse.dotnetPath`, `pulse.enginePath`, `pulse.shadowRoot` en scope `machine`.
- Shadow copy protégée par un marqueur `.pulse-shadow` ; dossier privé sous Linux/macOS.
- Liens du survol limités aux commandes `pulse.goToTest` et `pulse.runTest`.
- Nouvelle commande **Pulse: Clean shadow copy and restart**.

### Corrections intégrées
- Couverture écrite au fil de l'eau (VSTest coupe le test host juste après le dernier test).
- DLL instrumentées écrites via un fichier temporaire (Mono.Cecil ne sait pas écrire le PDB dans un flux).
- Plus de lignes en double dans la sortie « Pulse ».
