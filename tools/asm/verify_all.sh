#!/usr/bin/env bash
set -euo pipefail

if [[ -d "/c/msys64/ucrt64/bin" ]]; then
    export PATH="/c/msys64/ucrt64/bin:$PATH"
fi

DIR="$(cd "$(dirname "$0")" && pwd)"
cd "$DIR"

CHECKS=(
    gc_dirty_check.sh
    mono_gc_collect_a_little_check.sh
    mono_wbarrier_check.sh
    mono_gc_safe_check.sh
    mono_conc_ht_check.sh
    unity_vis_scan_check.sh
    unity_nav_skip_check.sh
    unity_light_count_check.sh
    is_smb_check.sh
    notify_invisible_check.sh
    unity_cull_reorder_check.sh
    ujob_wait_check.sh
    ujob_lane_guts_check.sh
    find_prop_check.sh
    shader_props_check.sh
    prep_params_check.sh
    per_obj_lights_check.sh
    find_lights_check.sh
    ui_rect_read_before_write_check.sh
    ui_rect_dirty_skip_check.sh
    ui_canvas_dedup_check.sh
    lod_loop_v3_check.sh
    lod_remove_sync_check.sh
    unity_mip_distsq_check.sh
    unity_mip_combine_check.sh
    unity_mip_update_check.sh
    unity_playable_traverse_check.sh
    unity_physx_shape_change_check.sh
    unity_stack_alloc_check.sh
    unity_animator_behaviours_check.sh
    unity_icalls_check.sh
    mono_array_clear_check.sh
    mono_wbarrier_range_check.sh
    meta_xr_audio_buzz_check.sh
)

passed=0
for s in "${CHECKS[@]}"; do
    echo "=== Running $s ==="
    bash "./$s"
    passed=$((passed + 1))
done

echo ""
echo "ALL $passed/${#CHECKS[@]} ASM VERIFICATION HARNESSES PASSED!"
