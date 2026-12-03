-- ============================================================================
-- Lonnii Desktop - grand livre detail setting
--
-- Additive only, IF NOT EXISTS, in a transaction. Apply after 037.
--
-- comptabilite_parametres.grand_livre_par_vente: États financiers > Grand livre
-- shows one line per sale (TRUE) or one line per day and account (FALSE, the
-- default). Chosen in Configuration. Every existing shop starts on FALSE.
-- ============================================================================

BEGIN;

ALTER TABLE comptabilite_parametres
    ADD COLUMN IF NOT EXISTS grand_livre_par_vente BOOLEAN NOT NULL DEFAULT FALSE;

COMMIT;
