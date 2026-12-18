# Pilotis

Outil Windows qui met à jour les pilotes du PC depuis les sources officielles, sans passer par des pages web.

- Détecte tous les composants et la version de chaque pilote installé.
- Cherche les pilotes signés dans le catalogue de Microsoft, sur nvidia.com (carte graphique) et sur amd.com (chipset, Radeon RX).
- Télécharge, vérifie la signature et installe, avec un point de restauration avant.
- Sauvegarde et restauration des pilotes, nettoyage des anciennes versions, export de la liste, historique.
- Mise à jour automatique des pilotes (une fois par semaine) et de Pilotis lui-même.

## Utilisation

Télécharge `Pilotis.exe` dans la [dernière version](https://github.com/mathiscavroy-ux/Pilotis/releases/latest) et lance-le. Il demande les droits administrateur, nécessaires pour installer des pilotes.

Une copie nommée `Pilotis-demo.exe` s'ouvre en démonstration : données fictives, rien n'est installé.

## Compilation

.NET 8 SDK, puis :

```
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```

## Crédits

Interface Avalonia. Police Barlow (SIL Open Font License, voir `Assets/Fonts/OFL.txt`). Icônes Material Design Icons (Apache 2.0).
