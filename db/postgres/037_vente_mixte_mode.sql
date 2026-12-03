-- ============================================================================
-- Lonnii Desktop - how the till sells a vente mixte product
--
-- Additive only, IF NOT EXISTS, in a transaction. Apply after 036.
--
-- products.vente_mixte_mode: for a product bought by the caisse and sold by the
-- bottle (vente_mixte), what one click in Ventes adds:
--   NULL      = ask "caisse ou bouteille" each time (what every existing
--               product keeps doing - nothing changes on the day this runs)
--   'detail'  = one bottle (the base unit)
--   'gros'    = one caisse (the bulk unit)
-- Chosen on the product form of a Débit de boisson shop.
-- ============================================================================

BEGIN;

ALTER TABLE products ADD COLUMN IF NOT EXISTS vente_mixte_mode VARCHAR(10);

COMMIT;
