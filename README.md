# PipouScan

Scanner, imprimer et copier avec ton imprimante réseau, sans le logiciel du fabricant.

## [Télécharger PipouScan](https://github.com/Shyria21/PipouScan/releases/latest/download/PipouScan.exe)

Pour Windows 10 et 11 (64 bits). Ouvre le fichier téléchargé, puis clique sur « Installer » : aucun droit administrateur n'est nécessaire. Ensuite, PipouScan te prévient quand une nouvelle version sort et l'installe en un clic, en gardant tes réglages.

Pour le retirer : Paramètres de Windows, Applications installées, PipouScan. Tes documents scannés restent sur le PC.

## Ce qu'il fait

- **Scanner** : vitre ou chargeur, PDF ou image, redressement automatique, texte des PDF lu et retrouvable par la recherche.
- **Imprimer** : PDF et images, recto verso, livret, plusieurs pages par feuille, choix du papier et de la qualité.
- **Copier** : en couleur ou en noir et blanc, sans passer par un fichier.
- **Plusieurs imprimantes** : chacune avec son nom et ses propres options.
- **Mini** : un petit panneau près de l'horloge, avec des raccourcis pour les scans habituels.

## Quelles imprimantes ?

Conçu et essayé avec une HP OfficeJet Pro 8130e. Les autres imprimantes réseau qui fonctionnent sans pilote (IPP avec PWG Raster pour imprimer, eSCL pour scanner) devraient convenir, mais n'ont pas été essayées. Les imprimantes seulement en USB ne sont pas prises en charge.

PipouScan est un projet personnel, sans lien avec HP.

## Si Windows affiche un avertissement

Au premier lancement, Windows peut afficher « Windows a protégé votre ordinateur ». PipouScan n'est pas signé par un certificat, donc Windows ne connaît pas son éditeur.

1. Vérifie que tu l'as bien téléchargé depuis cette page.
2. Clique sur « Informations complémentaires », puis sur « Exécuter quand même ».

Si ton antivirus signale un virus, ne force pas l'ouverture.

## Tes données

PipouScan n'envoie tes documents nulle part : ils ne vont qu'à ton imprimante, et le texte est lu par Windows, sur ton PC. Il demande aussi à GitHub si une nouvelle version existe, ce qui se désactive dans les réglages.

Tout est rangé dans `%LOCALAPPDATA%\Programs\PipouScan` : le programme, et `Donnees` (réglages, journal, texte des documents chiffré pour ton compte Windows, pages en cours). Sans installation, les données sont dans `%LOCALAPPDATA%\PipouScan`.

## Pour les développeurs

Il faut le SDK .NET 10.

- Compiler : `dotnet publish src/PipouScan.csproj -c Release -o dist`
- Tester, sans papier ni encre, avec trois fausses imprimantes : `dotnet run --project tests`. Ajouter l'adresse d'une vraie imprimante vérifie aussi les réglages auprès d'elle, sans rien imprimer.
- Fausses imprimantes seules : `dotnet run --project tests -- faux <dossier de traces> <image JPEG>` (adresses 127.0.0.2 à 127.0.0.4).
- Essayer l'application sans fenêtre visible : définir `PIPOUSCAN_DIR` (dossier de réglages séparé) et `PIPOUSCAN_INVISIBLE=1`.
- Essayer l'installation à part : définir `PIPOUSCAN_ESSAI_RACINE` (dossier d'essai). Sans fenêtre : `PipouScan.exe --install --quiet` et `PipouScan.exe --uninstall --quiet`. Avec `PIPOUSCAN_INVISIBLE=1`, `PIPOUSCAN_MAJ_TEST` remplace GitHub par un serveur de ce PC.

Le code est dans `src/` : `Escl.cs` (scanner), `Ipp.cs` (imprimante), `Printers.cs` (liste, capacités, recherche sur le réseau), `Printing.cs` (mise en page), `Imaging.cs` (images et PDF), `Text.cs` (lecture du texte, recherche, fusion), `Installer.cs` et `InstallWindow.cs` (installation), `Updater.cs` (nouvelles versions), `Bridge.cs` (lien avec l'interface), `ui/` (interface).

## Publier une nouvelle version

1. Changer `<Version>` dans `src/PipouScan.csproj` et décrire les changements dans `NOUVEAUTES.md`.
2. Envoyer avec GitHub Desktop : GitHub teste, fabrique et publie le programme.
