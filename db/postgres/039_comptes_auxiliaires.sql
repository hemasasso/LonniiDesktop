-- ============================================================================
-- Lonnii Desktop - comptes de tiers (comptes auxiliaires)
--
-- Additive only, IF NOT EXISTS, in a transaction. Apply after 038.
--
-- clients.compte_numero:   the client's own account under 41 Clients (41101, 41102...)
-- suppliers.compte_numero: the supplier's own account under 40 Fournisseurs (40101...)
--
-- Left NULL here: the API numbers every row without one, per shop, oldest first,
-- the first time the shop's clients / suppliers / grand livre are read. A number
-- is never changed afterwards.
-- ============================================================================

BEGIN;

ALTER TABLE clients ADD COLUMN IF NOT EXISTS compte_numero VARCHAR(20);
ALTER TABLE suppliers ADD COLUMN IF NOT EXISTS compte_numero VARCHAR(20);

COMMIT;
