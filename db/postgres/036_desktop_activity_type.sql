-- ============================================================================
-- Lonnii Desktop - activity type
--
-- Additive only, IF NOT EXISTS, in a transaction. Apply after 035.
--
-- desktop_activity_type: 'commerce' (Ventes régulières / boutique), 'services',
-- 'cave' (sold by the caisse and its fractions), 'debit_boisson' (sold by the
-- bottle) or 'pharmacie'. NULL = a new espace whose
-- admin has not chosen yet (read as commerce until then).
-- desktop_services_stock: a services shop that also keeps a stock
-- ("Gérer aussi un stock").
--
-- Chosen by the shop itself (first sign-in, then Configuration); a shop's
-- computer sends it here with its name and colour. They shape what the apps
-- show, never what a user may do.
--
-- Starting value: 'commerce' for every row that exists today, so no shop is
-- asked and nothing changes on the day this is applied. Rows created later
-- start NULL. Safe to re-run: only NULL rows that existed before are touched
-- on the first run (the column did not exist), later runs touch nothing new
-- because the UPDATE runs only when the column is being added.
-- ============================================================================

BEGIN;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM information_schema.columns
        WHERE table_name = 'groupes' AND column_name = 'desktop_activity_type'
    ) THEN
        ALTER TABLE groupes ADD COLUMN desktop_activity_type VARCHAR(20);
        UPDATE groupes SET desktop_activity_type = 'commerce';
    END IF;
END $$;

ALTER TABLE groupes ADD COLUMN IF NOT EXISTS desktop_services_stock BOOLEAN NOT NULL DEFAULT FALSE;

COMMIT;
