# Clés publiques des acteurs

Un fichier par acteur, nommé d'après son `Id` (le `from` de ses enveloppes) :

| Acteur     | Fichier                                                       |
|------------|---------------------------------------------------------------|
| une BP     | `COM-0112.pub.pem`                                            |
| un service | `SERV-coop.pub.pem`, `SERV-log.pub.pem`, `SERV-time.pub.pem`  |

L'extension est `.pub.pem` : un fichier d'un autre nom (par exemple `COM-0112.pem`) est ignoré.

Contenu : la clé publique RSA (2048 bits ou plus) au format PEM SubjectPublicKeyInfo :

```
-----BEGIN PUBLIC KEY-----
MIIBIjANBgkqhkiG9w0BAQEFAAOCAQ8AMIIBCgKCAQEA...
-----END PUBLIC KEY-----
```

Les clés SSH (`ssh-ed25519 AAAA...`, `ssh-rsa AAAA...`) ne conviennent pas.

Générer une paire avec OpenSSL :

```bash
openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:2048 -out private.pem   # reste chez vous
openssl pkey -in private.pem -pubout -out COM-0112.pub.pem                          # à ajouter ici
```

Les services (SERV-Coop, SERV-Log, SERV-Time) lisent ce dossier à chaque vérification, monté en lecture
seule sur `/pubkeys` (variable `PUBKEYS_DIR`) : une clé ajoutée est prise en compte sans redémarrage.
Au démarrage, chaque service affiche sa clé publique et signale si son propre fichier manque ou ne
correspond pas.

Ce dossier **définit le réseau de confiance** : on n'y entre que par l'ajout de sa clé, par une pull
request sur le dépôt, et il n'y a aucune autre validation. Un acteur dont le fichier est ici peut envoyer
toutes les commandes ; retirer son fichier l'exclut. La relecture de la PR garantit que la clé appartient
bien à l'acteur.
