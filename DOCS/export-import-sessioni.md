# Export / import di sessioni tra macchine

Portare una o più conversazioni Claude Code su un'altra macchina, in un unico file
zip da copiare (OneDrive, chiavetta, email…). Sulla macchina di destinazione le
sessioni appaiono in lista e `claude --resume` funziona subito.

## Il formato: un bundle zip

```
conversations.zip
├─ manifest.json          → Version, ExportedUtc, Sessions: [{ SessionId, SourceWorkingDirectory }]
├─ 8f3a…c2.jsonl          → transcript raw, byte-identico a quello locale
└─ 1d9e…77.jsonl
```

Solo dati: nessun codice, nessuna esecuzioni. L'import non esegue nulla contenuto
nel bundle, scrive solo i `.jsonl`.

## Come si esporta

- **Menu contestuale della tile** → *Export session…* (una sola conversazione).
- **Pulsante "Export selected"** nella barra di stato → tutte le conversazioni spuntate.

In entrambi i casi `SessionTransfer.Export` crea lo zip: prima il `manifest.json`,
poi un `<sessionId>.jsonl` per conversazione (copia byte-per-byte del file in
`~/.claude/projects/…`). Se un `.jsonl` è scomparso nel frattempo, quella sessione
viene saltata senza bloccare le altre.

## Come si importa

Pulsante **Import** nella barra di stato:

1. `Peek` ispeziona lo zip senza estrarre e chiede conferma con il numero di sessioni.
2. Se una cartella di origine **non esiste** sulla macchina target, appare una
   finestra di mappatura: una riga per ogni cartella mancante, con il percorso
   originale (sola lettura), una casella per la destinazione e un pulsante
   **Browse…**. Le righe possono essere lasciate vuote: prima di OK viene
   mostrato un avviso con il numero di sessioni interessate. **Cancel**
   annulla l'intero import. Le cartelle di origine che **esistono** già non
   vengono chieste: importazione automatica.
3. `Import` ripristina ogni `.jsonl` in
   `~/.claude/projects/<EncodeFolder(destinazione)>/<sessionId>.jsonl`; se la
   destinazione non è la cartella originale, il campo `cwd` del transcript viene
   riscritto riga per riga, così che `claude --resume` risolve dal nuovo
   percorso.
4. File già presente localmente → **skipped**, non viene mai sovrascritto;
   righe lasciate vuote → sessioni **non importate**.
5. A fine operazione: ri-scansione automatica della lista e riepilogo
   (importate / già presenti / non mappate / non ripristinabili).

## Il punto chiave: cartella, cwd e transcript in sync

`claude --resume <id>` trova una sessione solo se il transcript sta in
`~/.claude/projects/<EncodeFolder(cwd)>` **e** viene avviato da quel `cwd`
(ogni `:`, `\`, `/` diventa `-`, vedi `ProjectScanner.EncodeFolder`).
Se la cartella originale esiste sulla macchina target, l'import ricostruisce
**esattamente** il percorso di archiviazione usato dalla macchina di origine,
senza toccare il transcript: il resume si comporta identicamente alla macchina
di partenza. Se la cartella **non** esiste, puoi mappare le sessioni a una
cartella valida sulla macchina target: il `.jsonl` viene messo in
`EncodeFolder(nuova cartella)` e ogni campo `cwd` del transcript viene
riscritto, così che `--resume` risolve dal nuovo percorso. Non viene
conservato alcuno storico dei vecchi path.

## Robustezza

- **Zip fatti a mano** (senza `manifest.json`): l'import legge il `cwd` dai primi
  500 righe del transcript; se non lo trova, la sessione è segnalata come non
  ripristinabile (non può risalire a una directory con certezza).
- **Id non validi** (estensioni o caratteri strani): ignorati.
- **Zip corrotto o non un zip**: `Peek` restituisce zero sessioni, nessun crash.

## Cosa NON viene portata

Pins, categorie e impostazioni restano locali a ogni macchina: il bundle è
solo il contenuto delle conversazioni.
