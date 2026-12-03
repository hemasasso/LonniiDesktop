-- ============================================================================
-- Lonnii Desktop - compte de contrepartie on a manual écriture (double entry)
--
-- Additive only, IF NOT EXISTS, in a transaction. Apply after 040.
--
-- bilan_ecritures.contrepartie_de_id: set on the second half of a double entry,
--   the id of the écriture it balances (same date, libellé and amount, débit and
--   crédit swapped, on the compte de contrepartie). NULL = an écriture of its own
--   or the first half. No foreign key: the API writes and deletes both together.
-- ============================================================================

BEGIN;

ALTER TABLE bilan_ecritures ADD COLUMN IF NOT EXISTS contrepartie_de_id INTEGER;
CREATE INDEX IF NOT EXISTS ix_bilan_ecritures_contrepartie_de_id ON bilan_ecritures (contrepartie_de_id);

COMMIT;
