# AirMirror — récepteur AirPlay pour Windows

> **Version française conservée pour référence.** L'application, son journal et le README
> principal sont désormais en anglais ([README.md](README.md)) : les lignes de journal
> citées plus bas sont celles de l'ancienne interface française, elles ne sont plus
> produites par l'application.

Transforme un PC Windows en récepteur AirPlay : l'écran de l'iPhone s'affiche **dans une
fenêtre au format iPhone** (pas en plein écran), avec le son sur les haut-parleurs ou le
casque du PC.

Utilisation : iPhone → Centre de contrôle → **Recopie de l'écran** → choisir le PC.
Aucune application à installer sur l'iPhone. Aucun contrôle de l'iPhone depuis le PC.

---

## 1. Décision d'architecture (et pourquoi)

### Ce qu'AirPlay exige réellement

La recopie d'écran AirPlay n'est pas un simple flux RTSP + H.264 :

| Brique | Rôle | Difficulté |
|---|---|---|
| mDNS/DNS-SD (`_airplay._tcp`, `_raop._tcp`) | faire apparaître le PC dans la liste iPhone | faisable |
| `/info`, `SETUP`, `RECORD`, `/stream` | négociation de la session | faisable (plists binaires) |
| **FairPlay (fp-setup + SAP)** | échange de clés AES de la session | **clés issues du rétro-ingénierie** |
| H.264 chiffré AES-CTR | la vidéo elle-même | nécessite les clés ci-dessus |
| AAC + NTP | audio + synchro labiale | faisable |

Le point bloquant est FairPlay : sans les clés de session, le flux vidéo reçu est
indéchiffrable. Ces clés ne sont pas publiques ; elles proviennent de la bibliothèque
`playfair` (rétro-ingénierie), utilisée par tous les récepteurs libres (RPiPlay, UxPlay,
shairport-sync, airplay2-receiver). Réécrire cette partie « proprement » n'est pas possible
sans partenariat Apple.

### Choix retenu

```
┌──────────────────────────────┐
│ AirMirror (WPF / .NET)       │  interface, volume, fenêtre miroir, pare-feu
│  MainWindow / Services       │
└──────────────┬───────────────┘
               │ processus enfant (arguments + logs)
┌──────────────▼───────────────┐
│ uxplay.exe  (moteur AirPlay) │  mDNS, FairPlay, H.264/AAC, GStreamer
│  GStreamer : d3d11videosink  │  → fenêtre vidéo native (celle qu'on redimensionne)
│              wasapisink      │  → périphérique audio par défaut de Windows
└──────────────────────────────┘
```

* **Moteur** : [UxPlay](https://github.com/FDH2/UxPlay) (GPLv3), la seule implémentation
  AirPlay *miroir* maintenue et compatible iOS récent. AirMirror utilise une révision fixe d’UxPlay 1.74 qui intègre son répondeur mDNS. Le SDK Bonjour d’Apple est facultatif. [Script de compilation](scripts/build-engine.sh)
* **Application** : WPF/.NET, sans aucune dépendance NuGet, qui apporte ce que le moteur
  ne fait pas : interface moderne, contrôle du volume, format de fenêtre « iPhone »,
  plein écran à la demande, déconnexion, règle de pare-feu, état de connexion.

### Ce que le protocole ne permet pas (et qui est donc assumé)

AirPlay est **unidirectionnel** : l'iPhone envoie image + son, le récepteur ne peut pas
piloter le téléphone (ni souris, ni clavier, ni modification du contenu). Les fonctions
demandées « ne pas contrôler l'iPhone / ne rien installer sur l'iPhone » sont donc
naturellement respectées — ce n'est pas une limitation de cette application mais du
protocole.

---

## 2. Licences et restrictions Apple — à lire avant toute diffusion

* **AirPlay n'est pas un protocole public.** Apple ne publie pas de spécification de
  réception ; les récepteurs officiels (AirServer, Reflector, téléviseurs, enceintes)
  passent par le programme **MFi**, avec puce d'authentification et échange de clés
  **MFi-SAP** (AES-128, ECDH Curve25519, signature RSA par la puce).
  Source : [Apple — Verifying accessories](https://support.apple.com/guide/security/verifying-accessories-sec70a4f377d/web).
* **UxPlay est GPLv3.** Le moteur utilise `playfair`, bibliothèque GPL dont le README
  d'UxPlay dit lui-même : *« The legal status of that library is unclear »*.
* **Conséquence pratique** :
  * usage **personnel / expérimental** : c'est le cadre de ce projet ;
  * **redistribution** de l'application avec le moteur ⇒ l'ensemble doit rester sous
    GPLv3, sources incluses (copyleft), et le risque lié aux constantes FairPlay
    (copyright Apple / DMCA §1201) reste entier ;
  * **produit commercial** ⇒ passer par une licence MFi ou un SDK de réception licencié
    (AirServer, etc.). Ce projet n'est pas un substitut à une licence Apple.

Rien dans ce dépôt ne contourne un DRM de contenu : les vidéos protégées (Apple TV,
Netflix…) s'affichent en noir, comme sur tout récepteur non certifié.

---

## 3. Installation

### Pré-requis

* Windows 10/11 64 bits, SDK .NET 11 pour compiler l’application.
* iPhone et PC sur **le même réseau Wi-Fi** (le profil réseau Windows doit être
  « Privé »).

### a) Compiler le moteur AirPlay (une seule fois, ~5-10 min)

1. Installer MSYS2 : `winget install MSYS2.MSYS2` (chemin par défaut `C:\msys64`).
2. Ouvrir un terminal **MSYS2 UCRT64** et lancer :

   ```bash
   bash /c/chemin/vers/Projet-iphone-pc/scripts/build-engine.sh
   ```

   La toute première exécution peut fermer le terminal (mise à jour de `msys2-runtime`) :
   **relancer le script**. À la fin, `engine/uxplay.exe` existe.

### b) Lancer l'application

```bash
dotnet run --project src/AirMirror/AirMirror.csproj
```

ou le binaire publié :

```bash
# Exe autonome (aucun .NET à installer sur la machine cible)
dotnet publish src/AirMirror/AirMirror.csproj -c Release -r win-x64 --self-contained true -o dist

# Le moteur doit être livré à côté de l'exe : l'application le cherche dans dist\engine\.
mkdir -p dist/engine
cp engine/uxplay.exe dist/engine/

# Archive prête à déposer dans une Release GitHub (dist/ est ignoré par git)
powershell -NoProfile -Command "Compress-Archive -Path 'dist\*' -DestinationPath 'dist-AirMirror-win-x64.zip' -Force"
```

Ne pas utiliser `-p:PublishSingleFile=true` : le WPF publié en fichier unique échoue au
démarrage (`BadImageFormatException` sur `DirectWriteForwarder.dll`). Le dossier `dist\`
(~140 Mo, 255 fichiers) se compresse à ~60 Mo.

Sur une autre machine, le moteur a toujours besoin de **GStreamer** (`C:\msys64\ucrt64\bin`,
voir §3 a) : l'exe embarque .NET, pas GStreamer.

### c) Autoriser le pare-feu

Dans l'application : bouton **« Autoriser le pare-feu Windows »** (demande UAC) —
crée une règle entrante pour `uxplay.exe` sur **tous les profils** (`Any`). C'est
volontaire : Windows classe très souvent un Wi-Fi domestique en « Public », et une règle
limitée au profil Privé n'aurait alors aucun effet. Sans cette règle, l'iPhone ne verra
pas le PC.

### d) Première connexion, pas à pas

1. **Un seul récepteur à la fois.** Fermez tout `uxplay.exe` resté ouvert (autre PC lancé
   à la main, ancienne instance) : deux moteurs avec la même adresse MAC se disputent
   l'annonce mDNS et peuvent bloquer la découverte.
2. **Lancer l'application** et lire les premières lignes du journal :

   ```
   Moteur démarré : …\engine\uxplay.exe (nom « Mon-PC », ports 47100-47102, 1920x1080 @ 60 i/s, décodeur d3d11h264dec)
   Contrôle réseau : TCP 47101 ✓ • mDNS (UDP 5353) ✓
   ```

   La ligne `Moteur démarré` donne la **cadence réelle** demandée à l'iPhone : si elle
   indique `30 i/s`, le profil actif est « Équilibré » (ou « Économique ») — choisir
   « Fluide » pour du 60 i/s. La ligne `Contrôle réseau` est le point clé : avec
   `mDNS (UDP 5353) ✗`, le PC n'est **pas** découvrable, même si tout le reste tourne.
3. **Statut de l'application** : « Prêt — en attente de l'iPhone » (pastille allumée).
4. **Même réseau** : iPhone et PC sur le même Wi-Fi, sans isolation des clients (option
   « isolation AP » / « réseau invité » désactivée sur la box).
5. **iPhone** : Centre de contrôle → **Recopie de l'écran** → le nom du PC (par défaut le
   nom de la machine, modifiable dans l'application).
6. **Ce qui doit apparaître quand ça marche** : `raop_rtp_mirror starting mirroring`
   (l'iPhone diffuse), puis `Client connecté : fenêtre miroir détectée.` et
   `Fenêtre miroir au format iPhone (…)` — la fenêtre 9:19,5 s'ouvre au centre de l'écran.

#### Lire le journal

| Ligne du journal | Signification / action |
|---|---|
| `mDNS indisponible (port 5353 déjà pris par …) : relance du moteur (1/2)` | l'application a détecté que le moteur n'avait pas obtenu le port mDNS et le relance (2 essais). Si les deux échouent, fermer le logiciel nommé dans la ligne (navigateur/éditeur avec mDNS, outil Apple) puis relancer la réception |
| `Contrôle réseau : … mDNS (UDP 5353) ✗` | le moteur tourne sans mDNS : le PC est invisible pour l'iPhone. Vérifier avec `Get-NetUDPEndpoint -OwningProcess <pid uxplay>` que 5353 figure bien dans la liste |
| `Contrôle réseau : TCP 47101 ✗` | le moteur n'écoute pas : port occupé ou moteur bloqué — redémarrer l'application |
| `raop_rtp_mirror starting mirroring` | l'iPhone diffuse : tout est correct côté réception |
| `raop_rtp_mirror tcp socket was closed by client` | l'iPhone a coupé (verrouillage, réseau perdu) — normal, une nouvelle connexion suffit |
| `409 Conflict: Server is connected to another client` / `rejecting new connection request from …` | un autre appareil est déjà connecté : bouton « Déconnecter », puis réessayer |
| `Client Authentication Failure (client proof not validated)` | association FairPlay refusée : redémarrer la réception et réessayer depuis l'iPhone |
| `ignoring AirPlay video streaming request (use option -hls …)` | requête vidéo HLS (apps TV/vidéo), sans rapport avec la recopie d'écran |
| `Le videosink … a échoué, nouvelle tentative avec autovideosink` | le sink/décodeur n'existe pas dans ce GStreamer ; les réglages DXVA reviennent au démarrage suivant |
| `Le moteur s'est arrêté.` | moteur tué ou planté ; « Démarrer la réception » |
| aucune ligne après `Initialized server socket(s)` | exactement le cas signalé par `Contrôle réseau … ✗` |

### e) Sur un autre PC : exe non signé, SmartScreen, antivirus

L'exe n'est **pas signé** (un certificat de signature de code coûte ~300 $/an). Il n'y a
rien à désactiver sur la plupart des PC, mais voici ce qui peut demander une action :

| Situation | Ce qui s'affiche | Quoi faire |
|---|---|---|
| Téléchargement par navigateur (SmartScreen) | « Windows a protégé votre PC » | *Informations complémentaires* → *Exécuter quand même* |
| Fichier marqué comme venant d'Internet | — | `Unblock-File .\AirMirror.exe` (PowerShell) ou Propriétés → *Débloquer* |
| **Contrôle intelligent des applications** actif (Windows 11 récent) | « Cette application ne peut pas s'exécuter » | pas de bouton « exécuter quand même » : il faut désactiver le SAC (Paramètres → Confidentialité et sécurité → Sécurité Windows → Contrôle des applications et du navigateur). C'est **définitif** : impossible à réactiver sans réinstaller Windows. État actuel : `reg query "HKLM\SYSTEM\CurrentControlSet\Control\CI\Policy" /v VerifiedAndReputablePolicyState` (0 = désactivé, 1 = actif) |
| Règle pare-feu à créer | UAC | élévation demandée par le bouton « Autoriser le pare-feu », ou *Autoriser l'accès* sur l'invite de Windows au premier lancement |
| Défenseur / antivirus tiers | faux positif possible (exe non signé, 140 Mo) | ajouter une exclusion, ou recompiler depuis les sources (§3 a + §3 b) |

Rien d'autre n'est nécessaire : pas de mode développeur, aucune fonctionnalité Windows à
ajouter (ni « Réception de fichiers », ni Miracast), et .NET n'est pas à installer puisque
l'exe est autonome. Seul **GStreamer** (§3 a) reste requis pour le moteur. Sur le PC de
développement, le SAC est à 0 : aucun réglage à toucher.

---

## 4. Fonctionnalités

| Demande | Implémentation |
|---|---|
| Réception AirPlay iPhone | moteur UxPlay (AirPlay 2 mirror) |
| Vidéo temps réel 1080p | `-s 1920x1080 -fps 60`, décodage H.264 matériel forcé en DXVA (`-vd d3d11h264dec`) |
| Son temps réel | `-as wasapisink` → haut-parleurs/casque par défaut |
| Fluidité adaptée au Wi-Fi | profils qualité (automatique ou manuel) pilotant cadence + résolution, cf. §4.1 |
| Mesure de latence | bouton « Mesurer » : RTT, gigue, perte et débit du lien, avec profil conseillé |
| Faible latence | image cadencée par horodatage par défaut ; case « Latence minimale » = `-vsync no` |
| Détection automatique | mDNS interne à UxPlay + ports fixes + règle de pare-feu |
| Bouton déconnecter | coupe la session (redémarrage du moteur, l'iPhone repasse en « non connecté ») |
| Plein écran | bouton dédié (Win32 `WS_POPUP` sur l'écran courant), **jamais par défaut** |
| Volume | API Core Audio (`IAudioEndpointVolume`) sur le périphérique de sortie par défaut |
| Fenêtre « comme le miroir iPhone » | fenêtre native dont la **zone cliente** (là où la vidéo s'affiche) fait exactement **9:19,5**, ~85 % de la hauteur d'écran, centrée, déplaçable ; le format est **réappliqué** si GStreamer redimensionne sa fenêtre (première image, rotation) |
| Interface moderne | WPF, thème sombre, sans dépendance externe |
| Pas de contrôle de l'iPhone | non supporté par le protocole, donc absent par construction |

### 4.1 Fluidité : cadence, résolution et mesure de latence

AirPlay n'envoie que ce que le récepteur demande : `-fps` et `-s` fixent la cadence et
la résolution maximales, donc le débit H.264. Trop haut pour le Wi-Fi → images
sautées et saccades ; trop bas → image molle.

Profils proposés (liste « QUALITÉ VIDÉO ») :

| Profil | Réglage | Usage |
|---|---|---|
| Automatique | choisi par la mesure réseau | par défaut après sélection |
| Fluide | 1920x1080 @ 60 i/s | Wi-Fi 5/6 proche de la box (mesuré ici : 865 Mbit/s, 1 ms) |
| Réactif | 1280x720 @ 60 i/s | lien moyen, on garde le mouvement fluide |
| Équilibré | 1920x1080 @ 30 i/s | lien moyen, on garde le détail fixe |
| Économique | 1280x720 @ 30 i/s | Wi-Fi faible, pertes ou gigue élevée |

La mesure (« Mesurer ») fait 8 pings vers l'iPhone quand une session est ouverte (adresse
lue dans la table TCP du moteur), sinon vers la passerelle, et lit le débit négocié de
l’interface que Windows utilise pour joindre cette adresse. Règle de choix automatique :

* perte ≥ 3 %, gigue ≥ 30 ms, RTT ≥ 80 ms ou lien < 40 Mbit/s → **Économique** ;
* perte > 0, gigue ≥ 18 ms, RTT ≥ 40 ms ou lien < 200 Mbit/s → **Réactif** ;
* gigue ≥ 10 ms, RTT ≥ 20 ms ou lien < 450 Mbit/s → **Équilibré** ;
* sinon → **Fluide**.

Un changement de profil relance le moteur. Pendant la recopie, AirMirror attend
la fin de la session avant de le relancer. Le bouton **Disconnect** applique le
changement immédiatement.

Décodage : `decodebin` (défaut d'UxPlay) retient `d3d12h264dec` (rang 258), que la doc
d'UxPlay déconseille sur certaines cartes NVIDIA. L'application force `d3d11h264dec`
(rang 257, DXVA) quand le plugin `libgstd3d11.dll` est présent, et retombe sur
`decodebin` en cas d'échec.

## 5. Réglages avancés

Saisir un mot de passe ou des identifiants dans l’application, puis cliquer sur
**Apply access settings**. Cocher **Only allow listed devices** pour activer la
liste. AirMirror utilise sa propre configuration de démarrage d’UxPlay pour que la
liste provienne des réglages de l’application. Appliquer une modification
redémarre le récepteur s’il est actif et met
fin à la session en cours. Si le fichier de réglages est illisible, vérifier et
appliquer les réglages d’accès avant de cliquer sur **Start receiving**. La
récupération conserve une copie du fichier précédent à côté du nouveau.

`%APPDATA%\AirMirror\settings.json` :

```json
{
  "DeviceName": "Mon-PC",
  "Port": 47100,
  "EnginePath": "",
  "VideoSink": "d3d11videosink force-aspect-ratio=true",
  "AudioSink": "wasapisink",
  "Resolution": "1920x1080",
  "Fps": 60,
  "Quality": "",
  "AutoProfile": "fluid",
  "VideoDecoder": "",
  "LowLatency": false,
  "KeepMirrorOnTop": false,
  "FitIPhoneWindow": true
}
```

* `Quality` : `"auto"` (mesure réseau), `"fluid"`, `"minimal"`, `"balanced"`, `"eco"`,
  ou vide pour utiliser `Resolution`/`Fps` tels quels.
* `AutoProfile` : dernier profil retenu par la mesure automatique.
* `VideoDecoder` : vide = `d3d11h264dec` si disponible, sinon `decodebin` ; forcer
  `"avdec_h264"` pour du décodage logiciel (utile seulement en cas de pilote cassé).
* `LowLatency` : `true` = `-vsync no` (latence minimale, la gigue réseau n'est plus
  lissée) ; `false` = image cadencée par horodatage, plus fluide.

* `EnginePath` : chemin explicite vers `uxplay.exe` (sinon recherche automatique :
  `engine\`, `C:\msys64\ucrt64\bin`, `PATH`).
* `AudioSink` : pour envoyer le son vers un **autre** périphérique que celui par défaut,
  utiliser `"wasapisink device=\"{guid}\""` (GUID donné par `gst-device-monitor-1.0 Audio`).
* `VideoSink` : `d3d11videosink force-aspect-ratio=true` (recommandé : image jamais
  déformée) ; l'application retombe automatiquement sur `autovideosink` si le sink ou
  l'option n'existe pas.
* `Port` : 3 ports TCP + 3 ports UDP consécutifs, utiles si un pare-feu est actif.

## 6. Dépannage

| Symptôme | Cause / solution |
|---|---|
| Le PC n'apparaît pas sur l'iPhone | pare-feu (bouton dédié), profil réseau Public, Wi-Fi différent, ou isolation des clients AP activée sur la box |
| Le PC apparaît puis disparaît | mDNS UDP 5353 bloqué, ou Bonjour/mDNS conflictuel : tester `uxplay -d` en console |
| Image figée, son OK | flux TCP vidéo interrompu (Wi-Fi instable) ; le moteur réinitialise après 5 timeouts NTP |
| Pas de son | `wasapisink` absent → mettre `"AudioSink": "directsoundsink"` |
| Écran noir sur du contenu Apple TV/Netflix | DRM, non supporté |
| Fenêtre trop grande / plein écran non voulu | décocher « Plein écran » si activé, ou `FitIPhoneWindow: true` |
| Saccadé | lancer « Mesurer » puis choisir le profil conseillé (ex. « Réactif » 720p 60) |
| Image fluide mais en retard (~0,2 s) | cocher « Latence minimale » (`-vsync no`) |

## 7. Vérifications effectuées

* `dotnet build` : **0 avertissement, 0 erreur**.
* `AirMirror.exe --selftest` : **7/7 OK** — paramètres persistés, arguments du moteur,
  `uxplay.exe` localisé (`engine\uxplay.exe`), DLL GStreamer localisées
  (`C:\msys64\ucrt64\bin`), périphérique audio par défaut, lecture/écriture du volume
  (67 % lu puis réécrit), énumération des fenêtres Win32.
* **Moteur compilé** depuis les sources UxPlay 1.74 (`scripts/build-engine.sh`, sortie
  `UxPlay version 1.74`), puis lancé seul : il annonce ses services en **mDNS**
  (socket UDP 5353 détenu par `uxplay.exe`) et écoute le port de contrôle AirPlay
  **TCP 47101** — c'est exactement ce qui rend le PC visible dans « Recopie de l'écran ».
* **Intégration** : au démarrage, l'application lance bien `uxplay.exe` automatiquement
  (vérifié : processus enfant + port 47101 en écoute), et capture son journal.
* `AirMirror.exe --selftest` : **10/10 OK**, dont « Mesure de latence réseau » —
  `192.168.1.254 : moy 1 ms, gigue 0,3 ms, perte 0 %, lien 865 Mbit/s → 1920x1080 @ 60 i/s`.
* **Latence du pipeline vidéo** mesurée avec le traceur `latency` de GStreamer sur la
  chaîne exacte d'UxPlay (`h264parse ! décodeur ! videoconvert ! videoscale !
  d3d11videosink`, 1080p, 120 images) :

  | Chaîne | Moyenne | p95 | Max |
  |---|---|---|---|
  | `d3d11h264dec` (DXVA) | **2,2 ms** | 4,0 ms | 30 ms (1re image) |
  | `avdec_h264` (logiciel) | 86,6 ms | 224 ms | 238 ms |
  | `d3d11h264dec` + `queue` (comme UxPlay) | 11,1 ms | 47,6 ms | 56,6 ms |

  Le `queue` d'UxPlay n'ajoute de l'attente que si le rendu n'absorbe pas les images :
  c'est le signe d'un décodeur trop lent (d'où le décodage matériel forcé). En 720p le
  rendu DXVA descend à 1,2 ms en moyenne.
* **Banc d'essai sans iPhone** (`build/livetest/`, jetable, refait à la demande) : la
  chaîne GStreamer exacte d'UxPlay est rejouée avec un flux H.264 de la taille d'un écran
  d'iPhone (`videotestsrc` 1170x2532@60 → `mfh264enc` → `h264parse` → `d3d11h264dec` →
  `videoconvert` → `videoscale` → `d3d11videosink force-aspect-ratio=true sync=true`) :
  **786 images en 14 s (~60 i/s), aucune image perdue, aucune erreur de négociation**.
* **Cadre de la fenêtre mesuré** sur la vraie fenêtre du `d3d11videosink` : le cadre
  Windows fait **39 px** en haut et 8 px de chaque côté à 100 % — et non 31 px comme
  supposé. Corrigé : le cadre est désormais **mesuré sur la fenêtre elle-même**
  (`GetWindowRect` − `GetClientRect`) au lieu d'être codé en dur, et le calcul porte sur
  la zone cliente. Vérifié par `SetWindowPos` sur cette fenêtre pendant le flux :
  `client=546x1183`, rapport **0,4615 = 9/19,5**, toujours stable 4 s plus tard (le sink ne
  reprend pas la main sur la taille).
* **Son** : la chaîne audio d'UxPlay (`audioconvert ! audioresample quality=10 ! level !
  wasapisink sync=true`) démarre et se termine sans erreur sur le périphérique par défaut
  (`wasapisink`, `faad`, `avdec_aac` tous présents). Le périphérique de sortie est suivi
  par identifiant : brancher un casque en cours de session redirige bien le volume.
* **Repli moteur corrigé** : `autovideosink` + `decodebin` ne sont plus conservés pour
  toute la session après un incident au démarrage ; les réglages prévus (DXVA) reviennent
  au démarrage suivant.
* **Diagnostic du démarrage** : 2,5 s après le lancement du moteur, l'application vérifie
  par PID que celui-ci détient bien ses sockets (TCP 47100-47102 et **UDP 5353 / mDNS**)
  et écrit `Contrôle réseau : … ✓/✗` dans le journal. Motif : il a été observé sur cette
  machine un moteur vivant et à l'écoute sans socket mDNS — invisible pour l'iPhone, et
  aucun message d'erreur. La distinction par processus est vérifiée par le selftest
  (`Contrôle des ports par processus`).
* **Règle de pare-feu** : l'application crée désormais une règle pour **tous les profils**
  (`Any`). Le Wi-Fi de test est classé « Public » par Windows : une règle limitée au profil
  Privé n'aurait rien autorisé.
* **Non vérifié** (aucun iPhone disponible sur la machine de build) : la connexion réelle
  d'un iPhone, la latence de bout en bout, l'effet visuel des profils, et le rendu du
  cadre sur un écran à mise à l'échelle > 100 % (le cadre y est mesuré, donc suivi, mais
  pas testé).

Voir §2 pour les limites de licence avant toute diffusion.
