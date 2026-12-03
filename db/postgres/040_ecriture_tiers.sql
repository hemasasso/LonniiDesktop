-- ============================================================================
-- Lonnii Desktop - client / fournisseur on a manual écriture
--
-- Additive only, IF NOT EXISTS, in a transaction. Apply after 039.
--
-- bilan_ecritures.tiers_type: 'client' or 'fournisseur' - who an écriture on
--   41 Clients / 40 Fournisseurs is for. Optional: NULL = the account as a whole.
-- bilan_ecritures.tiers_id:   the client's or supplier's id, or 'divers'
--   (41100 Clients divers / 40100 Fournisseurs divers).
-- ============================================================================

BEGIN;

ALTER TABLE bilan_ecritures ADD COLUMN IF NOT EXISTS tiers_type VARCHAR(20);
ALTER TABLE bilan_ecritures ADD COLUMN IF NOT EXISTS tiers_id VARCHAR(64);

COMMIT;
